using System.Security.Claims;
using GrainLedger.Api.Features.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GrainLedger.Api.Features.Capture;

public sealed record PesticideIngredientInput(Guid SubstanceId, decimal Concentration, string ConcentrationUnit);
public sealed record PesticideUseInput(string TargetPest, decimal MaxAmountPerHa, string ProductUnit,
    int? PhiDays, bool PhiSimulated);
public sealed record PesticideProductInput(Guid MarketId, string Name, string Category, string SourceReference,
    IReadOnlyList<PesticideIngredientInput> Ingredients, IReadOnlyList<PesticideUseInput> Uses,
    bool IsArchived = false, int? ExpectedVersion = null);

public static class PesticideProductEndpoints
{
    public static IEndpointRouteBuilder MapPesticideProductEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/pesticide-products").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Pesticide product references");
        group.MapGet("", ListAsync);
        group.MapPost("", CreateAsync);
        group.MapPut("/{id:guid}", UpdateAsync);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(Guid? companyId, Guid? marketId, string? q,
        bool? includeArchived, ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var scope = await ReadCompanyAsync(companyId, principal, access, db, ct);
        if (scope is null) return Results.Forbid();
        if (q?.Length > 100) return Invalid("q", "Search text is too long.");
        var query = db.PesticideProducts.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId);
        if (marketId.HasValue) query = query.Where(x => x.MarketId == marketId);
        if (includeArchived != true || scope.Value.Role != Roles.CustomerManager) query = query.Where(x => !x.IsArchived);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(x => EF.Functions.ILike(x.Name, pattern, "\\"));
        }
        var products = await query.OrderBy(x => x.Name).Take(501).ToArrayAsync(ct);
        var hasMore = products.Length > 500;
        products = products.Take(500).ToArray();
        var ids = products.Select(x => x.Id).ToArray();
        var ingredients = await db.PesticideProductIngredients.AsNoTracking().Where(x => ids.Contains(x.ProductId))
            .OrderBy(x => x.ProductId).ThenBy(x => x.SubstanceId).ToArrayAsync(ct);
        var uses = await db.PesticideProductUses.AsNoTracking().Where(x => ids.Contains(x.ProductId))
            .OrderBy(x => x.ProductId).ThenBy(x => x.TargetPest).ToArrayAsync(ct);
        var substanceIds = ingredients.Select(x => x.SubstanceId).Distinct().ToArray();
        var names = await db.ActiveSubstances.AsNoTracking().Where(x => substanceIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        return Results.Ok(new { items = products.Select(p => View(p, ingredients, uses, names)).ToArray(),
            hasMore });
    }

    private static async Task<IResult> CreateAsync(PesticideProductInput input, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actor = await ManagerAsync(principal, access, db, ct);
        if (actor is null) return Results.Forbid();
        var error = await ValidateAsync(input, db, ct);
        if (error is not null) return error;
        var name = input.Name.Trim();
        if (await db.PesticideProducts.AnyAsync(x => x.CompanyId == actor.Value.CompanyId &&
            x.MarketId == input.MarketId && x.Name.ToLower() == name.ToLower(), ct))
            return Results.Conflict(new { code = "PRODUCT_ALREADY_EXISTS" });
        var row = new PesticideProduct { Id = Guid.NewGuid(), CompanyId = actor.Value.CompanyId,
            MarketId = input.MarketId, Name = name, Category = input.Category.Trim(),
            SourceReference = input.SourceReference.Trim(), IsArchived = input.IsArchived,
            RecordedBy = actor.Value.ActorId, RecordedAt = clock.GetUtcNow() };
        db.PesticideProducts.Add(row);
        AddChildren(db, row, input);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { return Results.Conflict(new { code = "PRODUCT_ALREADY_EXISTS" }); }
        return Results.Created($"/api/pesticide-products/{row.Id}", new { row.Id, row.Version });
    }

    private static async Task<IResult> UpdateAsync(Guid id, PesticideProductInput input, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var actor = await ManagerAsync(principal, access, db, ct);
        if (actor is null) return Results.Forbid();
        var error = await ValidateAsync(input, db, ct);
        if (error is not null) return error;
        if (input.ExpectedVersion is null or < 1) return Invalid("expectedVersion", "Current version is required.");
        var row = await db.PesticideProducts.SingleOrDefaultAsync(x => x.Id == id && x.CompanyId == actor.Value.CompanyId, ct);
        if (row is null) return Results.NotFound();
        if (row.Version != input.ExpectedVersion) return Results.Problem(statusCode: 412, title: "Reload the product before editing.");
        row.MarketId = input.MarketId; row.Name = input.Name.Trim(); row.Category = input.Category.Trim();
        row.SourceReference = input.SourceReference.Trim(); row.IsArchived = input.IsArchived; row.Version++;
        db.PesticideProductIngredients.RemoveRange(db.PesticideProductIngredients.Where(x => x.ProductId == id));
        db.PesticideProductUses.RemoveRange(db.PesticideProductUses.Where(x => x.ProductId == id));
        AddChildren(db, row, input);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Results.Problem(statusCode: 412, title: "Reload the product before editing."); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { return Results.Conflict(new { code = "PRODUCT_ALREADY_EXISTS" }); }
        return Results.Ok(new { row.Id, row.Version });
    }

    private static void AddChildren(AppDbContext db, PesticideProduct row, PesticideProductInput input)
    {
        foreach (var i in input.Ingredients)
            db.PesticideProductIngredients.Add(new PesticideProductIngredient { Id = Guid.NewGuid(),
                CompanyId = row.CompanyId, ProductId = row.Id, SubstanceId = i.SubstanceId,
                Concentration = i.Concentration, ConcentrationUnit = i.ConcentrationUnit.Trim().ToUpperInvariant() });
        foreach (var use in input.Uses)
            db.PesticideProductUses.Add(new PesticideProductUse { Id = Guid.NewGuid(), CompanyId = row.CompanyId,
                ProductId = row.Id, TargetPest = use.TargetPest.Trim(), MaxAmountPerHa = use.MaxAmountPerHa,
                ProductUnit = use.ProductUnit.Trim().ToUpperInvariant(), PhiDays = use.PhiDays,
                PhiSimulated = use.PhiSimulated });
    }

    private static async Task<IResult?> ValidateAsync(PesticideProductInput input, AppDbContext db, CancellationToken ct)
    {
        if (input.MarketId == Guid.Empty || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 300 ||
            string.IsNullOrWhiteSpace(input.Category) || input.Category.Length > 50 ||
            string.IsNullOrWhiteSpace(input.SourceReference) || input.SourceReference.Length > 1000 ||
            input.Ingredients is null or { Count: 0 or > 20 } || input.Uses is null or { Count: 0 or > 30 })
            return Invalid("product", "Market, product name, category, source, ingredients and uses are required.");
        if (input.Ingredients.Any(x => x.SubstanceId == Guid.Empty || x.Concentration <= 0 || x.Concentration > 100000 ||
                string.IsNullOrWhiteSpace(x.ConcentrationUnit) ||
                x.ConcentrationUnit.Trim().ToUpperInvariant() is not ("G/L" or "G/KG" or "MG/L" or "MG/KG" or "%")) ||
            input.Ingredients.Select(x => x.SubstanceId).Distinct().Count() != input.Ingredients.Count)
            return Invalid("ingredients", "Use distinct known substances and positive label concentrations.");
        if (input.Uses.Any(x => string.IsNullOrWhiteSpace(x.TargetPest) || x.TargetPest.Length > 300 ||
                x.MaxAmountPerHa <= 0 || x.MaxAmountPerHa > 100000 ||
                string.IsNullOrWhiteSpace(x.ProductUnit) ||
                x.ProductUnit.Trim().ToUpperInvariant() is not ("L" or "KG") || x.PhiDays is < 0 or > 3650 ||
                x.PhiSimulated && x.PhiDays is null) ||
            input.Uses.Select(x => x.TargetPest.Trim().ToUpperInvariant()).Distinct().Count() != input.Uses.Count)
            return Invalid("uses", "Uses need distinct targets, a maximum dose, unit and a valid PHI.");
        if (!await db.Markets.AnyAsync(x => x.Id == input.MarketId, ct)) return Invalid("marketId", "Market does not exist.");
        var substanceIds = input.Ingredients.Select(x => x.SubstanceId).ToArray();
        if (await db.ActiveSubstances.CountAsync(x => substanceIds.Contains(x.Id), ct) != substanceIds.Length)
            return Invalid("ingredients", "An active substance does not exist.");
        return null;
    }

    private static object View(PesticideProduct p, PesticideProductIngredient[] ingredients,
        PesticideProductUse[] uses, Dictionary<Guid, string> names) => new { p.Id, p.CompanyId, p.MarketId,
            p.Name, p.Category, p.SourceReference, status = "DEMO_REFERENCE", p.IsArchived, p.Version,
            ingredients = ingredients.Where(x => x.ProductId == p.Id).Select(x => new { x.SubstanceId,
                substanceName = names.GetValueOrDefault(x.SubstanceId), x.Concentration, x.ConcentrationUnit }).ToArray(),
            uses = uses.Where(x => x.ProductId == p.Id).Select(x => new { x.TargetPest, x.MaxAmountPerHa,
                x.ProductUnit, x.PhiDays, x.PhiSimulated }).ToArray() };

    private static async Task<(Guid CompanyId, string Role)?> ReadCompanyAsync(Guid? requestedCompany,
        ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return null;
        var user = await db.Users.AsNoTracking().Where(x => x.Id == id && x.IsActive)
            .Select(x => new { x.Role, x.OrganizationId }).SingleOrDefaultAsync(ct);
        if (user is null) return null;
        if (user.Role == Roles.Farmer && user.OrganizationId is null && requestedCompany.HasValue)
        {
            var allowed = await db.Set<FarmerAccessLink>().AsNoTracking().AnyAsync(x => x.UserId == id &&
                x.CompanyId == requestedCompany && x.Status == "ACTIVE", ct);
            return allowed ? (requestedCompany.Value, user.Role) : null;
        }
        if (user.Role is not (Roles.CustomerManager or Roles.PurchasingStaff) || user.OrganizationId is not { } company ||
            requestedCompany.HasValue && requestedCompany != company || !await access.CanAccessOrganizationAsync(company, ct))
            return null;
        return (company, user.Role);
    }

    private static async Task<(Guid CompanyId, Guid ActorId)?> ManagerAsync(ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var scope = await ReadCompanyAsync(null, principal, access, db, ct);
        if (scope is null || scope.Value.Role != Roles.CustomerManager ||
            !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return null;
        return (scope.Value.CompanyId, id);
    }

    private static IResult Invalid(string key, string message) => Results.ValidationProblem(
        new Dictionary<string, string[]> { [key] = [message] });
}
