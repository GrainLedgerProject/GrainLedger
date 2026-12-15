using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GrainLedger.Api.Data;
using GrainLedger.Api.Features.Capture;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GrainLedger.Api.IntegrationTests;

public sealed class CaptureMarketContextTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Setup(Guid Company, Guid UserId, Guid Plot, Guid Season, Guid Variety, Guid Market, Guid Substance, HttpClient Client);
    private async Task<Setup> SeedAsync()
    {
        var company = await factory.SeedOrganizationAsync(OrganizationKind.Customer);
        var (user, session) = await factory.SeedUserAsync(Roles.PurchasingStaff, company.Id);
        var client = factory.CreateRealCookieClient(user, session);
        var csrf = await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var farmer = new Farmer { Id = Guid.NewGuid(), CompanyId = company.Id, Code = Guid.NewGuid().ToString("N"), Name = "Context farmer", CreatedAt = DateTimeOffset.UtcNow };
        var plot = new Plot { Id = Guid.NewGuid(), CompanyId = company.Id, FarmerId = farmer.Id,
            Code = Guid.NewGuid().ToString("N"), AreaHa = 1m, BoundaryGeojson = "{\"type\":\"Point\",\"coordinates\":[106,10]}" };
        var season = new CropSeason { Id = Guid.NewGuid(), CompanyId = company.Id, Name = "Context season", StartsOn = new(2026,1,1), EndsOn = new(2027,12,31) };
        var variety = new RiceVariety { Id = Guid.NewGuid(), Code = Guid.NewGuid().ToString("N"), Name = "Context rice" };
        var market = new Market { Id = Guid.NewGuid(), Code = Guid.NewGuid().ToString("N"), Name = "Context market" };
        var substance = new ActiveSubstance { Id = Guid.NewGuid(), Code = Guid.NewGuid().ToString("N"), Name = "Context substance" };
        db.AddRange(farmer,plot,season,variety,market,substance); await db.SaveChangesAsync();
        return new(company.Id,user.Id,plot.Id,season.Id,variety.Id,market.Id,substance.Id,client);
    }
    private static object Create(Setup s, Guid id, Guid operation, DateTimeOffset time, Guid? market, string? note) => new
    {
        deviceId="market-context-test",clientOperationId=operation,capturedAt=time,payloadSchemaVersion=1,
        payload=new { entityId=id,plotId=s.Plot,seasonId=s.Season,riceVarietyId=s.Variety,targetMarketId=market,commitmentNote=note }
    };

    [Fact]
    public async Task Context_roundtrip_normalization_replay_and_changed_payload_conflict()
    {
        var s=await SeedAsync(); using var client=s.Client;
        var id=Guid.NewGuid(); var op=Guid.NewGuid(); var time=DateTimeOffset.UtcNow;
        var request=Create(s,id,op,time,s.Market,"  notebook 42  ");
        var created=await client.PostAsJsonAsync("/api/plot-seasons",request);
        Assert.Equal(HttpStatusCode.Created,created.StatusCode);
        var result=(await created.Content.ReadFromJsonAsync<PlotSeasonResponse>())!;
        Assert.Equal(s.Market,result.TargetMarketId); Assert.Equal("notebook 42",result.CommitmentNote); Assert.Equal("Context market",result.TargetMarketName);
        Assert.Equal(HttpStatusCode.OK,(await client.PostAsJsonAsync("/api/plot-seasons",Create(s,id,op,time,s.Market,"notebook 42"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await client.PostAsJsonAsync("/api/plot-seasons",Create(s,id,op,time,s.Market,"different"))).StatusCode);
        var detail=(await client.GetFromJsonAsync<PlotSeasonReferenceResponse>($"/api/plot-seasons/{id}"))!;
        Assert.Equal(s.Market,detail.TargetMarketId); Assert.Equal("notebook 42",detail.CommitmentNote);
        var list=(await client.GetFromJsonAsync<PlotSeasonListResponse>($"/api/plot-seasons?plotId={s.Plot}"))!;
        Assert.Equal("Context market",Assert.Single(list.Items).TargetMarketName);
        var options=(await client.GetFromJsonAsync<CaptureMarketOptions>("/api/plot-seasons/market-options"))!;
        Assert.Contains(options.Items,x=>x.Id==s.Market);
        using var scope=factory.Services.CreateScope(); var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1,await db.OfflineOperations.CountAsync(x=>x.ClientOperationId==op));
        Assert.Equal(1,await db.BusinessEvents.CountAsync(x=>x.CorrelationId==op));
    }

    [Fact]
    public async Task Update_omission_preserves_explicit_null_clears_and_stale_or_in_use_is_rejected()
    {
        var s=await SeedAsync(); using var client=s.Client; var id=Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Created,(await client.PostAsJsonAsync("/api/plot-seasons",Create(s,id,Guid.NewGuid(),DateTimeOffset.UtcNow,s.Market,"initial"))).StatusCode);
        object Basic(int version)=>new {plotId=s.Plot,seasonId=s.Season,riceVarietyId=s.Variety,expectedVersion=version};
        var oldClient=await client.PutAsJsonAsync($"/api/plot-seasons/{id}",Basic(1));
        Assert.Equal(HttpStatusCode.OK,oldClient.StatusCode);
        Assert.Equal("initial",(await oldClient.Content.ReadFromJsonAsync<PlotSeasonReferenceResponse>())!.CommitmentNote);
        Assert.Equal(HttpStatusCode.PreconditionFailed,(await client.PutAsJsonAsync($"/api/plot-seasons/{id}",Basic(1))).StatusCode);
        var cleared=await client.PutAsJsonAsync($"/api/plot-seasons/{id}",new {plotId=s.Plot,seasonId=s.Season,riceVarietyId=s.Variety,expectedVersion=2,targetMarketId=(Guid?)null,commitmentNote=(string?)null});
        Assert.Equal(HttpStatusCode.OK,cleared.StatusCode);
        var clearResult=(await cleared.Content.ReadFromJsonAsync<PlotSeasonReferenceResponse>())!;
        Assert.Null(clearResult.TargetMarketId); Assert.Null(clearResult.CommitmentNote);
        var declaration=await client.PostAsJsonAsync("/api/spray-declarations",new {deviceId="context-spray",clientOperationId=Guid.NewGuid(),capturedAt=DateTimeOffset.UtcNow,payloadSchemaVersion=2,
            payload=new {entityId=Guid.NewGuid(),plotSeasonId=id,appliedOn=new DateOnly(2026,1,1),informationSource="Farmer note",items=new[]{new {productName="Test product",substanceId=s.Substance}}}});
        Assert.Equal(HttpStatusCode.Created,declaration.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await client.PutAsJsonAsync($"/api/plot-seasons/{id}",new {plotId=s.Plot,seasonId=s.Season,riceVarietyId=s.Variety,expectedVersion=3,targetMarketId=s.Market,commitmentNote="changed after use"})).StatusCode);
    }

    [Fact]
    public async Task Invalid_context_does_not_create_records_and_company_scope_is_enforced()
    {
        var s=await SeedAsync(); using var client=s.Client;
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsJsonAsync("/api/plot-seasons",Create(s,Guid.NewGuid(),Guid.NewGuid(),DateTimeOffset.UtcNow,Guid.Empty,null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsJsonAsync("/api/plot-seasons",Create(s,Guid.NewGuid(),Guid.NewGuid(),DateTimeOffset.UtcNow,s.Market,new string('a',2001)))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await client.PostAsJsonAsync("/api/plot-seasons",Create(s,Guid.NewGuid(),Guid.NewGuid(),DateTimeOffset.UtcNow,Guid.NewGuid(),null))).StatusCode);
        var id=Guid.NewGuid(); Assert.Equal(HttpStatusCode.Created,(await client.PostAsJsonAsync("/api/plot-seasons",Create(s,id,Guid.NewGuid(),DateTimeOffset.UtcNow,null,"  "))).StatusCode);
        var noTarget=(await client.PostAsJsonAsync($"/api/plot-seasons/{id}/spray-advisory-preview",new {substanceIds=new[]{s.Substance}}));
        var noTargetBody=(await noTarget.Content.ReadFromJsonAsync<SprayAdvisoryResponse>())!;
        Assert.Equal("NO_TARGET_MARKET",noTargetBody.Status); Assert.Null(noTargetBody.CommitmentNote); Assert.Equal("REFERENCE_ONLY",noTargetBody.AdvisoryKind);
        var other=await SeedAsync(); using var otherClient=other.Client;
        Assert.Equal(HttpStatusCode.NotFound,(await otherClient.GetAsync($"/api/plot-seasons/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await otherClient.PostAsJsonAsync($"/api/plot-seasons/{id}/spray-advisory-preview",new {substanceIds=new[]{s.Substance}})).StatusCode);
        var (exporter,session)=await factory.SeedUserAsync(Roles.ExportStaff,s.Company);
        using var exporterClient=factory.CreateRealCookieClient(exporter,session);
        Assert.Equal(HttpStatusCode.Forbidden,(await exporterClient.GetAsync("/api/plot-seasons/market-options")).StatusCode);
    }

    [Fact]
    public async Task Assigned_plot_season_cannot_be_edited_or_retired_while_farmer_can_submit()
    {
        var s=await SeedAsync(); using var client=s.Client; var id=Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Created,(await client.PostAsJsonAsync("/api/plot-seasons",Create(s,id,Guid.NewGuid(),DateTimeOffset.UtcNow,s.Market,"Assigned context"))).StatusCode);
        var (farmerUser,session)=await factory.SeedUserAsync(Roles.Farmer,null);
        using (var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var farmerId=await db.Plots.Where(x=>x.Id==s.Plot).Select(x=>x.FarmerId).SingleAsync();
            var link=new FarmerAccessLink {Id=Guid.NewGuid(),CompanyId=s.Company,FarmerId=farmerId,UserId=farmerUser.Id,GrantedBy=s.UserId,GrantedAt=DateTimeOffset.UtcNow};
            db.Add(link); await db.SaveChangesAsync();
            db.Add(new FarmerPlotSeasonAssignment {Id=Guid.NewGuid(),CompanyId=s.Company,AccessLinkId=link.Id,PlotSeasonId=id,StartsOn=new(2026,1,1),EndsOn=new(2027,12,31),AssignedBy=s.UserId,AssignedAt=DateTimeOffset.UtcNow});
            await db.SaveChangesAsync();
        }
        var detail=(await client.GetFromJsonAsync<PlotSeasonReferenceResponse>($"/api/plot-seasons/{id}"))!;
        Assert.False(detail.CanEdit); Assert.False(detail.CanDelete);
        var list=(await client.GetFromJsonAsync<PlotSeasonListResponse>($"/api/plot-seasons?plotId={s.Plot}"))!;
        Assert.False(Assert.Single(list.Items).CanEdit);
        Assert.Equal(HttpStatusCode.Conflict,(await client.PutAsJsonAsync($"/api/plot-seasons/{id}",new {plotId=s.Plot,seasonId=s.Season,riceVarietyId=s.Variety,expectedVersion=1,commitmentNote="Changed"})).StatusCode);
        using var remove=new HttpRequestMessage(HttpMethod.Delete,$"/api/plot-seasons/{id}") { Content=JsonContent.Create(new {version=1}) };
        Assert.Equal(HttpStatusCode.Conflict,(await client.SendAsync(remove)).StatusCode);
    }

    [Fact]
    public async Task Procurement_context_and_provenance_are_snapshots_not_live_market_labels()
    {
        using var scenario = await LedgerScenario.CreateAsync(factory);
        var marketId=Guid.NewGuid();
        using (var seedScope=factory.Services.CreateScope())
        {
            var db=seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Markets.Add(new Market {Id=marketId,Code=Guid.NewGuid().ToString("N"),Name="Original market label"});
            var ps=await db.PlotSeasons.SingleAsync(x=>x.Id==scenario.PlotSeasonId);
            ps.TargetMarketId=marketId; ps.CommitmentNote="Signed field note"; await db.SaveChangesAsync();
        }
        var receipt=(await LedgerScenario.SendAsync(scenario.Purchaser,HttpMethod.Post,"/api/procurements",scenario.ReceiptBody(Guid.NewGuid(),["100"]))).Deserialize<ProcurementResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("Original market label",Assert.Single(receipt.Items).PlotSeasonContext!.TargetMarketName);
        using (var changeScope=factory.Services.CreateScope())
        {
            var db=changeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var market=await db.Markets.SingleAsync(x=>x.Id==marketId); market.Name="Current catalog label"; await db.SaveChangesAsync();
        }
        var detail=(await scenario.Purchaser.GetFromJsonAsync<SourceLotResponse>($"/api/source-lots/{receipt.Items[0].SourceLotId}"))!;
        Assert.Equal("Original market label",detail.PlotSeasonContext!.TargetMarketName);
        Assert.Equal("Signed field note",detail.PlotSeasonContext.CommitmentNote);
        Assert.Equal("0",detail.UsableStockKg);
        using var scope=factory.Services.CreateScope(); var ctx=scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await ctx.Database.OpenConnectionAsync();
        await using var tx=await ctx.Database.BeginTransactionAsync();
        var reader=new SourceProvenanceReader();
        var source=Assert.Single(await reader.ReadAsync((Npgsql.NpgsqlConnection)ctx.Database.GetDbConnection(),
            (Npgsql.NpgsqlTransaction)Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(tx),
            scenario.Accounts["customer"].User.Id,scenario.OwnerId,[receipt.Items[0].LotId],default));
        Assert.Equal("Original market label",source.PlotSeasonContext!.TargetMarketName);
        Assert.Empty(await reader.ReadAsync((Npgsql.NpgsqlConnection)ctx.Database.GetDbConnection(),
            (Npgsql.NpgsqlTransaction)Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(tx),
            scenario.Accounts["foreignCustomer"].User.Id,scenario.OwnerId,[receipt.Items[0].LotId],default));
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Advisory_is_reference_only_uses_paddy_not_rice_and_never_writes_evidence()
    {
        var s=await SeedAsync(); using var client=s.Client; var id=Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Created,(await client.PostAsJsonAsync("/api/plot-seasons",Create(s,id,Guid.NewGuid(),DateTimeOffset.UtcNow,s.Market,null))).StatusCode);
        using var scope=factory.Services.CreateScope(); var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var mill=await factory.SeedOrganizationAsync(OrganizationKind.Mill);
        var (admin,adminSession)=await factory.SeedUserAsync(Roles.Administrator,mill.Id);
        using var adminClient=factory.CreateRealCookieClient(admin,adminSession);
        var csrf=await adminClient.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        adminClient.DefaultRequestHeaders.Add("X-CSRF-TOKEN",csrf.GetProperty("token").GetString());
        foreach (var code in new[] { "RICE", "PADDY" })
            if (!await db.Commodities.AnyAsync(x => x.Code == code))
                Assert.Equal(HttpStatusCode.Created,(await adminClient.PostAsJsonAsync("/api/commodities",new {code,name=code})).StatusCode);
        var rice=await db.Commodities.SingleAsync(x=>x.Code=="RICE");
        var paddy=await db.Commodities.SingleAsync(x=>x.Code=="PADDY");
        var published=DateTimeOffset.UtcNow.AddDays(-1);
        var riceVersion=new MrlVersion {Id=Guid.NewGuid(),MarketId=s.Market,CommodityId=rice.Id,VersionNo=1,Status="PUBLISHED",EffectiveFrom=published,PublishedAt=published,PublishedBy=s.UserId,SourceRef="SIMULATED RICE REFERENCE"};
        db.MrlVersions.Add(riceVersion); db.MrlLimits.Add(new MrlLimit {Id=Guid.NewGuid(),MrlVersionId=riceVersion.Id,SubstanceId=s.Substance,LimitValue=9m,Unit="mg/kg"}); await db.SaveChangesAsync();
        async Task<SprayAdvisoryResponse> Preview()=> (await (await client.PostAsJsonAsync($"/api/plot-seasons/{id}/spray-advisory-preview",new {substanceIds=new[]{s.Substance,s.Substance}})).Content.ReadFromJsonAsync<SprayAdvisoryResponse>())!;
        var missing=await Preview(); Assert.Equal("MRL_NOT_AVAILABLE",missing.Status); Assert.Equal(paddy.Id,missing.Commodity!.Id); Assert.Null(missing.MrlVersion);
        var paddyVersion=new MrlVersion {Id=Guid.NewGuid(),MarketId=s.Market,CommodityId=paddy.Id,VersionNo=1,Status="PUBLISHED",EffectiveFrom=published,PublishedAt=published,PublishedBy=s.UserId,SourceRef="SIMULATED PADDY REFERENCE"};
        db.MrlVersions.Add(paddyVersion); db.MrlLimits.Add(new MrlLimit {Id=Guid.NewGuid(),MrlVersionId=paddyVersion.Id,SubstanceId=s.Substance,LimitValue=0.012345m,Unit="mg/kg"}); await db.SaveChangesAsync();
        var eventCount=await db.BusinessEvents.CountAsync();
        var available=await Preview(); Assert.Equal("AVAILABLE",available.Status); Assert.Equal("REFERENCE_ONLY",available.AdvisoryKind);
        Assert.Equal("0.012345",Assert.Single(available.Items).LimitValue); Assert.Equal("SIMULATED PADDY REFERENCE",available.MrlVersion!.SourceRef);
        Assert.Equal(eventCount,await db.BusinessEvents.CountAsync());
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsJsonAsync($"/api/plot-seasons/{id}/spray-advisory-preview",new {substanceIds=new[]{Guid.NewGuid()}})).StatusCode);
    }
}
