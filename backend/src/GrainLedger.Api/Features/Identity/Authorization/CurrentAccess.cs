using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Identity;

public sealed class CurrentAccess(IHttpContextAccessor accessor, AppDbContext db) : ICurrentAccess
{
    private static readonly object CacheKey = new();
    private sealed record CachedActor(Guid UserId, ActiveActor? Actor);

    public async Task<ActiveActor?> GetActiveActorAsync(CancellationToken cancellationToken = default)
    {
        var http = accessor.HttpContext;
        var principal = http?.User;
        if (principal?.Identity?.IsAuthenticated != true || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
            return null;
        if (http!.Items.TryGetValue(CacheKey, out var boxed) && boxed is CachedActor cached && cached.UserId == id)
            return cached.Actor;
        var actor = await db.Users.AsNoTracking()
            .Where(x => x.Id == id && x.IsActive)
            .Select(x => new ActiveActor(x.Id, x.Role, x.OrganizationId, x.Organization != null ? x.Organization.Kind : null))
            .SingleOrDefaultAsync(cancellationToken);
        http.Items[CacheKey] = new CachedActor(id, actor);
        return actor;
    }

    public async Task<bool> HasPermissionAsync(string permission, CancellationToken cancellationToken = default)
    {
        var actor = await GetActiveActorAsync(cancellationToken);
        return actor?.Role is { } role && Roles.All.TryGetValue(role, out var definition) && definition.Permissions.Contains(permission);
    }

    public async Task<bool> CanAccessOrganizationAsync(Guid organizationId, CancellationToken cancellationToken = default)
    {
        var actor = await GetActiveActorAsync(cancellationToken);
        return actor?.Role is { } role && Roles.All.ContainsKey(role) && actor.OrganizationId == organizationId;
    }
}
