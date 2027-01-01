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

public sealed class FarmerWorkflowTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Scenario(Guid CompanyId, Guid FarmerId, Guid PlotSeasonId, Guid AssignmentId, Guid LinkId,
        User FarmerUser, HttpClient Farmer, HttpClient Staff);
    private static object Command(object payload, int version=0, Guid? operation=null) => new
    {deviceId="farmer-tests",clientOperationId=operation??Guid.NewGuid(),capturedAt=new DateTimeOffset(2026,1,2,8,0,0,TimeSpan.Zero),expectedVersion=version,payload};
    private string InvitationToken(string email)
    {
        var url = factory.Email.InvitationUrl(email);
        using var json = JsonDocument.Parse(Uri.UnescapeDataString(url.Split("#farmer-invite=", 2)[1]));
        return json.RootElement.GetProperty("token").GetString()!;
    }
    private async Task<HttpClient> Client(User user,LoginSession session)
    {
        var client=factory.CreateRealCookieClient(user,session);
        var csrf=await client.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN",csrf.GetProperty("token").GetString());return client;
    }
    private async Task<Scenario> Setup()
    {
        var company=await factory.SeedOrganizationAsync(OrganizationKind.Customer);
        var (staffUser,staffSession)=await factory.SeedUserAsync(Roles.PurchasingStaff,company.Id);
        var (farmerUser,farmerSession)=await factory.SeedUserAsync(null);
        var staff=await Client(staffUser,staffSession);var farmer=await Client(farmerUser,farmerSession);
        var farmerId=Guid.NewGuid();var plotId=Guid.NewGuid();var seasonId=Guid.NewGuid();var ps=Guid.NewGuid();
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Farmers.Add(new Farmer{Id=farmerId,CompanyId=company.Id,Code="F"+Guid.NewGuid().ToString("N"),Name="Farmer source",CreatedAt=DateTimeOffset.UtcNow});
            db.Plots.Add(new Plot{Id=plotId,CompanyId=company.Id,FarmerId=farmerId,Code="P"+Guid.NewGuid().ToString("N"),AreaHa=1,BoundaryGeojson="{\"type\":\"Point\",\"coordinates\":[106,10]}"});
            db.CropSeasons.Add(new CropSeason{Id=seasonId,CompanyId=company.Id,Name="Season",StartsOn=new DateOnly(2020,1,1),EndsOn=new DateOnly(2035,12,31)});
            await db.SaveChangesAsync();
            db.PlotSeasons.Add(new PlotSeason{Id=ps,CompanyId=company.Id,PlotId=plotId,SeasonId=seasonId,RiceVariety="ST25"});await db.SaveChangesAsync();
        }
        var invite=await Post(staff,"/api/farmer-access/invitations",Command(new{farmerId,email=farmerUser.Email}));
        var accepted=await Post(farmer,"/api/farmer-access/invitations/accept",Command(new{token=InvitationToken(farmerUser.Email)}));
        var link=accepted.GetProperty("id").GetGuid();
        var assignments=await staff.GetFromJsonAsync<JsonElement>($"/api/farmer-access/links/{link}/assignments");
        var assigned=Assert.Single(assignments.GetProperty("items").EnumerateArray());
        Assert.Equal(ps,assigned.GetProperty("plotSeasonId").GetGuid());
        return new(company.Id,farmerId,ps,assigned.GetProperty("id").GetGuid(),link,farmerUser,farmer,staff);
    }
    private static async Task<JsonElement> Post(HttpClient client,string path,object request)
    {
        var response=await client.PostAsJsonAsync(path,request);var body=await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode,$"{path}: {(int)response.StatusCode}: {body}");return JsonDocument.Parse(body).RootElement.Clone();
    }
    private static object Input(Guid assignment,string product="Farmer's notebook")=>new{assignmentId=assignment,appliedOn="2026-01-01",evidenceRef="NOTE-01",items=new[]{new{productName=product,substanceId=(Guid?)null}}};

    [Fact]
    public async Task Farmer_records_spray_without_staff_review_and_retry_does_not_duplicate_it()
    {
        var s=await Setup();
        var command=Command(new{assignmentId=s.AssignmentId,appliedOn="2026-01-01",evidenceRef="FIELD-01",treatedAreaHa="1",
            items=new[]{new{productName="Demo product",substanceId=(Guid?)null,appliedAmount="0.5",appliedUnit="L"}}});
        var recorded=await Post(s.Farmer,"/api/farmer/me/spray-records",command);
        var retried=await Post(s.Farmer,"/api/farmer/me/spray-records",command);
        Assert.Equal("RECORDED",recorded.GetProperty("status").GetString());
        Assert.Equal(recorded.GetProperty("id").GetGuid(),retried.GetProperty("id").GetGuid());
        var officialId=recorded.GetProperty("officialDeclarationId").GetGuid();
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1,await db.SprayDeclarations.CountAsync(x=>x.Id==officialId&&x.PlotSeasonId==s.PlotSeasonId&&x.RecordedBy==s.FarmerUser.Id));
        Assert.Equal(1,await db.SprayItems.CountAsync(x=>x.DeclarationId==officialId));
        Assert.Equal(1,await db.Set<FarmerSprayRevision>().CountAsync(x=>x.SubmissionId==recorded.GetProperty("id").GetGuid()));
        Assert.Equal(HttpStatusCode.Conflict,(await s.Farmer.PostAsJsonAsync("/api/farmer/me/spray-records",
            Command(new{assignmentId=s.AssignmentId,appliedOn="2026-01-02",evidenceRef="NO-SPRAY",noSpraysConfirmed=true,items=Array.Empty<object>()}))).StatusCode);
    }
    [Fact]
    public async Task Farmer_can_supply_missing_amount_without_creating_a_second_spray()
    {
        var s=await Setup();
        var recorded=await Post(s.Farmer,"/api/farmer/me/spray-records",Command(new{
            assignmentId=s.AssignmentId,appliedOn="2026-01-01",treatedAreaHa="1",
            items=new[]{new{productName="Demo product",substanceId=(Guid?)null}}}));
        var id=recorded.GetProperty("id").GetGuid();
        var originalId=recorded.GetProperty("officialDeclarationId").GetGuid();
        string originalFingerprint;
        using(var beforeScope=factory.Services.CreateScope())
            originalFingerprint=(await PreharvestEndpoints.FactsAsync(
                beforeScope.ServiceProvider.GetRequiredService<AppDbContext>(),s.CompanyId,s.PlotSeasonId,CancellationToken.None)).Fingerprint;
        var correction=Command(new{itemIndex=0,appliedAmount="2",appliedUnit="L"},1);
        var route=$"/api/farmer/me/spray-records/{id}/amount-correction";
        Assert.Equal(HttpStatusCode.BadRequest,(await s.Farmer.PostAsJsonAsync(route,
            Command(new{appliedAmount="2",appliedUnit="L"},1))).StatusCode);
        var updated=await Post(s.Farmer,route,correction);
        var replacementId=updated.GetProperty("officialDeclarationId").GetGuid();
        Assert.NotEqual(originalId,replacementId);
        Assert.Equal(replacementId,(await Post(s.Farmer,route,correction)).GetProperty("officialDeclarationId").GetGuid());
        Assert.Equal(HttpStatusCode.PreconditionFailed,(await s.Farmer.PostAsJsonAsync(route,
            Command(new{itemIndex=0,appliedAmount="3",appliedUnit="L"},1))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await s.Farmer.PostAsJsonAsync(route,
            Command(new{itemIndex=0,appliedAmount="3",appliedUnit="L"},2))).StatusCode);
        using var scope=factory.Services.CreateScope();
        var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(originalId,(await db.SprayDeclarations.SingleAsync(x=>x.Id==replacementId)).SupersedesDeclarationId);
        Assert.Null((await db.SprayItems.SingleAsync(x=>x.DeclarationId==originalId)).AppliedAmount);
        Assert.Equal(2m,(await db.SprayItems.SingleAsync(x=>x.DeclarationId==replacementId)).AppliedAmount);
        Assert.Equal(1,await CurrentSprayDeclarations.Query(db).CountAsync(x=>x.PlotSeasonId==s.PlotSeasonId));
        Assert.Equal(2,await db.Set<FarmerSprayRevision>().CountAsync(x=>x.SubmissionId==id));
        var facts=await PreharvestEndpoints.FactsAsync(db,s.CompanyId,s.PlotSeasonId,CancellationToken.None);
        Assert.Equal(1,facts.SprayCount);
        Assert.NotEqual(originalFingerprint,facts.Fingerprint);
        Assert.Equal(1,facts.IncompleteSprayItemCount); // The product still has no identified active substance.
        var calendar=await s.Farmer.GetFromJsonAsync<JsonElement>($"/api/crop-calendar/plot-seasons/{s.PlotSeasonId}");
        var spray=Assert.Single(calendar.GetProperty("events").EnumerateArray(),x=>x.GetProperty("kind").GetString()=="SPRAY");
        Assert.Equal(2m,spray.GetProperty("sprayProducts")[0].GetProperty("appliedAmount").GetDecimal());
    }
    [Fact]
    public async Task Farmer_can_correct_recorded_spray_date_product_and_area_without_erasing_history()
    {
        var scenario = await Setup();
        var original = await Post(scenario.Farmer, "/api/farmer/me/spray-records", Command(new {
            assignmentId = scenario.AssignmentId, appliedOn = "2026-01-01", treatedAreaHa = "1",
            items = new[] { new { productName = "Original product", substanceId = (Guid?)null,
                appliedAmount = "0.5", appliedUnit = "L" } } }));
        var id = original.GetProperty("id").GetGuid();
        var oldDeclarationId = original.GetProperty("officialDeclarationId").GetGuid();
        var route = $"/api/farmer/me/spray-records/{id}/correction";
        var correctedCommand = Command(new { assignmentId = scenario.AssignmentId, appliedOn = "2026-01-02",
            treatedAreaHa = "0.8", items = new[] { new { productName = "Correct product", substanceId = (Guid?)null,
                appliedAmount = "0.4", appliedUnit = "L" } } }, 1);
        var corrected = await Post(scenario.Farmer, route, correctedCommand);
        var currentDeclarationId = corrected.GetProperty("officialDeclarationId").GetGuid();
        Assert.NotEqual(oldDeclarationId, currentDeclarationId);
        Assert.Equal(currentDeclarationId, (await Post(scenario.Farmer, route, correctedCommand))
            .GetProperty("officialDeclarationId").GetGuid());
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await scenario.Farmer.PostAsJsonAsync(route,
            Command(new { assignmentId = scenario.AssignmentId, appliedOn = "2026-01-03",
                treatedAreaHa = "1", items = new[] { new { productName = "Another", substanceId = (Guid?)null } } }, 1))).StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(oldDeclarationId, (await db.SprayDeclarations.SingleAsync(x => x.Id == currentDeclarationId)).SupersedesDeclarationId);
        Assert.Equal(new DateOnly(2026, 1, 1), (await db.SprayDeclarations.SingleAsync(x => x.Id == oldDeclarationId)).AppliedOn);
        Assert.Equal(2, await db.Set<FarmerSprayRevision>().CountAsync(x => x.SubmissionId == id));
        Assert.Equal(1, await CurrentSprayDeclarations.Query(db).CountAsync(x => x.PlotSeasonId == scenario.PlotSeasonId));
        var calendar = await scenario.Farmer.GetFromJsonAsync<JsonElement>($"/api/crop-calendar/plot-seasons/{scenario.PlotSeasonId}");
        var spray = Assert.Single(calendar.GetProperty("events").EnumerateArray(), x => x.GetProperty("kind").GetString() == "SPRAY");
        Assert.Equal(new DateOnly(2026, 1, 2), DateOnly.Parse(spray.GetProperty("date").GetString()!));
    }
    [Fact]
    public async Task Amount_correction_accepts_different_label_basis_but_rejects_other_farmer()
    {
        var s=await Setup();
        var other=await Setup();
        var substanceId=Guid.NewGuid();
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ActiveSubstances.Add(new ActiveSubstance{Id=substanceId,Code="C"+Guid.NewGuid().ToString("N"),Name="Test ingredient"});
            await db.SaveChangesAsync();
        }
        var recorded=await Post(s.Farmer,"/api/farmer/me/spray-records",Command(new{
            assignmentId=s.AssignmentId,appliedOn="2026-01-01",treatedAreaHa="1",
            items=new[]{new{productName="Powder",substanceId,
                labelConcentration="200",labelConcentrationUnit="G/KG"}}}));
        var id=recorded.GetProperty("id").GetGuid();
        var route=$"/api/farmer/me/spray-records/{id}/amount-correction";
        Assert.Equal(HttpStatusCode.NotFound,(await other.Farmer.PostAsJsonAsync(route,
            Command(new{itemIndex=0,appliedAmount="2",appliedUnit="KG"},1))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await s.Farmer.PostAsJsonAsync(route,
            Command(new{itemIndex=0,appliedAmount="2",appliedUnit="L"},1))).StatusCode);
    }
    [Fact]
    public async Task Farmer_record_accepts_amount_unit_independent_of_label_basis()
    {
        var s = await Setup();
        var substanceId = Guid.NewGuid();
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ActiveSubstances.Add(new ActiveSubstance { Id = substanceId, Code = "C" + Guid.NewGuid().ToString("N"), Name = "Test ingredient" });
            await db.SaveChangesAsync();
        }
        var response = await s.Farmer.PostAsJsonAsync("/api/farmer/me/spray-records", Command(new {
            assignmentId = s.AssignmentId, appliedOn = "2026-01-01", treatedAreaHa = "1",
            items = new[] { new { productName = "Actatoc 200WP", substanceId = (Guid?)null,
                appliedAmount = "0.5", appliedUnit = "L", labelConcentration = (string?)null,
                labelConcentrationUnit = (string?)null, ingredients = new[] {
                    new { substanceId, labelConcentration = "200", labelConcentrationUnit = "G/KG" } } } } }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<AppDbContext>().SprayDeclarations
            .AnyAsync(x => x.PlotSeasonId == s.PlotSeasonId));
    }
    [Fact]
    public async Task Farmer_can_record_no_spray_or_finish_an_older_draft_without_review()
    {
        var noSpray=await Setup();
        var recorded=await Post(noSpray.Farmer,"/api/farmer/me/spray-records",Command(new{
            assignmentId=noSpray.AssignmentId,appliedOn="2026-01-01",evidenceRef="SIGNED-NOTE",
            noSpraysConfirmed=true,items=Array.Empty<object>()}));
        Assert.Equal("RECORDED",recorded.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null,recorded.GetProperty("officialDeclarationId").ValueKind);

        var old=await Setup();
        var draft=await Post(old.Farmer,"/api/farmer/me/spray-submissions",Command(Input(old.AssignmentId)));
        var finished=await Post(old.Farmer,$"/api/farmer/me/spray-submissions/{draft.GetProperty("id").GetGuid()}/record",Command(new{},1));
        Assert.Equal("RECORDED",finished.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null,finished.GetProperty("officialDeclarationId").ValueKind);
    }

    [Fact]
    public async Task Owned_plot_seasons_are_assigned_on_acceptance_and_when_created_later()
    {
        var s = await Setup();
        var initial = await s.Farmer.GetFromJsonAsync<JsonElement>("/api/farmer/me/assignments");
        Assert.Equal(s.PlotSeasonId, Assert.Single(initial.GetProperty("items").EnumerateArray()).GetProperty("plotSeasonId").GetGuid());

        var plotId = Guid.NewGuid(); var seasonId = Guid.NewGuid(); var varietyId = Guid.NewGuid(); var plotSeasonId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Plots.Add(new Plot { Id = plotId, CompanyId = s.CompanyId, FarmerId = s.FarmerId,
                Code = "P" + Guid.NewGuid().ToString("N"), AreaHa = 1,
                BoundaryGeojson = "{\"type\":\"Point\",\"coordinates\":[106,10]}" });
            db.CropSeasons.Add(new CropSeason { Id = seasonId, CompanyId = s.CompanyId, Name = "Next season",
                StartsOn = new DateOnly(2026,1,1), EndsOn = new DateOnly(2035,12,31) });
            db.RiceVarieties.Add(new RiceVariety { Id = varietyId, Code = "V" + Guid.NewGuid().ToString("N"), Name = "Test rice" });
            await db.SaveChangesAsync();
        }
        var created = await s.Staff.PostAsJsonAsync("/api/plot-seasons", new {
            deviceId = "farmer-tests", clientOperationId = Guid.NewGuid(), capturedAt = DateTimeOffset.UtcNow,
            payloadSchemaVersion = 1, payload = new { entityId = plotSeasonId, plotId, seasonId, riceVarietyId = varietyId }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var assignments = await s.Farmer.GetFromJsonAsync<JsonElement>("/api/farmer/me/assignments");
        Assert.Contains(assignments.GetProperty("items").EnumerateArray(), x => x.GetProperty("plotSeasonId").GetGuid() == plotSeasonId);
    }

    [Fact]
    public async Task Invitation_uses_the_email_saved_on_the_farmer_record()
    {
        var s = await Setup();
        var record = await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmers/{s.FarmerId}");
        Assert.True(record.GetProperty("canEdit").GetBoolean());
        var updated = await s.Staff.PutAsJsonAsync($"/api/farmers/{s.FarmerId}", new {
            code = record.GetProperty("code").GetString(), name = record.GetProperty("name").GetString(),
            contact = (string?)null, email = s.FarmerUser.Email, expectedVersion = record.GetProperty("version").GetInt32() });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Staff.PutAsJsonAsync($"/api/farmers/{s.FarmerId}", new {
            code = record.GetProperty("code").GetString(), name = "Changed field source",
            contact = (string?)null, email = s.FarmerUser.Email, expectedVersion = 2 })).StatusCode);
        var invited = await Post(s.Staff, "/api/farmer-access/invitations", Command(new { farmerId = s.FarmerId }));
        Assert.Equal(s.FarmerUser.Email, invited.GetProperty("email").GetString());
        Assert.True(invited.GetProperty("emailSent").GetBoolean());
        var invitationUrl = factory.Email.InvitationUrl(s.FarmerUser.Email);
        Assert.StartsWith("https://farmer.example.test/#farmer-invite=", invitationUrl);
        var invitationData = JsonDocument.Parse(Uri.UnescapeDataString(invitationUrl.Split("#farmer-invite=", 2)[1])).RootElement;
        Assert.False(invited.TryGetProperty("token", out _));
        Assert.Equal(InvitationToken(s.FarmerUser.Email), invitationData.GetProperty("token").GetString());
        Assert.Equal(s.FarmerUser.Email.ToLowerInvariant(), invitationData.GetProperty("email").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Staff.PostAsJsonAsync("/api/farmer-access/invitations",
            Command(new { farmerId = s.FarmerId, email = "other@example.test" }))).StatusCode);
    }

    [Fact]
    public async Task Failed_invitation_email_does_not_create_a_pending_invitation()
    {
        var s = await Setup();
        var before = await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmer-access/invitations?farmerId={s.FarmerId}");
        factory.Email.FailDelivery = true;
        try
        {
            var response = await s.Staff.PostAsJsonAsync("/api/farmer-access/invitations", Command(new { farmerId = s.FarmerId, email = s.FarmerUser.Email }));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally { factory.Email.FailDelivery = false; }
        var after = await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmer-access/invitations?farmerId={s.FarmerId}");
        Assert.Equal(before.GetProperty("items").GetArrayLength(), after.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Staff_access_lists_and_reviews_can_be_scoped_to_one_farmer()
    {
        var s = await Setup();
        var otherFarmer = Guid.NewGuid();
        await Post(s.Farmer, "/api/farmer/me/spray-submissions", Command(Input(s.AssignmentId)));
        var ownLinks = await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmer-access/links?farmerId={s.FarmerId}");
        var ownInvites = await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmer-access/invitations?farmerId={s.FarmerId}");
        var ownReviews = await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmer-spray-reviews?farmerId={s.FarmerId}");
        Assert.Single(ownLinks.GetProperty("items").EnumerateArray());
        Assert.Single(ownInvites.GetProperty("items").EnumerateArray());
        Assert.Single(ownReviews.GetProperty("items").EnumerateArray());
        var otherLinks = await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmer-access/links?farmerId={otherFarmer}");
        var otherInvites = await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmer-access/invitations?farmerId={otherFarmer}");
        var otherReviews = await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmer-spray-reviews?farmerId={otherFarmer}");
        Assert.Empty(otherLinks.GetProperty("items").EnumerateArray());
        Assert.Empty(otherInvites.GetProperty("items").EnumerateArray());
        Assert.Empty(otherReviews.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Overview_shows_only_linked_farmer_receipts_and_hides_them_after_revocation()
    {
        using var scenario = await LedgerScenario.CreateAsync(factory, policies: false);
        var pending = scenario.Accounts["pending"];
        var invite = await Post(scenario.Purchaser, "/api/farmer-access/invitations",
            Command(new { farmerId = scenario.FarmerId, email = pending.User.Email }));
        var accepted = await Post(pending.Client, "/api/farmer-access/invitations/accept",
            Command(new { token = InvitationToken(pending.User.Email) }));
        var own = await LedgerScenario.SendAsync(scenario.Purchaser, HttpMethod.Post, "/api/procurements",
            scenario.ReceiptBody(Guid.NewGuid(), ["100"]));
        var ownItem = own.GetProperty("items")[0].GetProperty("id").GetGuid();
        var purchase = new CreateProcurementCostRequest("farmer-tests", Guid.NewGuid(), DateTimeOffset.UtcNow, 1,
            new ProcurementCostInput(Guid.NewGuid(), "PURCHASE", ownItem, "VND", "7000", null,
                DateOnly.FromDateTime(DateTime.UtcNow)));
        Assert.Equal(HttpStatusCode.Created, (await scenario.Purchaser.PostAsJsonAsync(
            $"/api/procurements/{own.GetProperty("id").GetGuid()}/costs", purchase)).StatusCode);
        var otherSource = await scenario.RegisterSourceAsync(scenario.Purchaser, scenario.OwnerId);
        var other = await LedgerScenario.SendAsync(scenario.Purchaser, HttpMethod.Post, "/api/procurements",
            scenario.ReceiptBody(Guid.NewGuid(), ["50"], farmerId: otherSource.Farmer, plotSeasonId: otherSource.PlotSeason));
        var otherPurchase = purchase with { ClientOperationId = Guid.NewGuid(), Payload = purchase.Payload! with
        { EntityId = Guid.NewGuid(), ProcurementItemId = other.GetProperty("items")[0].GetProperty("id").GetGuid(), UnitPricePerKg = "9000" } };
        Assert.Equal(HttpStatusCode.Created, (await scenario.Purchaser.PostAsJsonAsync(
            $"/api/procurements/{other.GetProperty("id").GetGuid()}/costs", otherPurchase)).StatusCode);
        var overview = await pending.Client.GetFromJsonAsync<JsonElement>("/api/farmer/me/overview");
        Assert.Single(overview.GetProperty("plots").EnumerateArray());
        Assert.Equal(own.GetProperty("code").GetString(), Assert.Single(overview.GetProperty("procurements").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal("PENDING_ARRIVAL", overview.GetProperty("procurements")[0].GetProperty("status").GetString());
        Assert.Equal(1, overview.GetProperty("purchaseSummary").GetProperty("totalLines").GetInt32());
        Assert.Equal(1, overview.GetProperty("purchaseSummary").GetProperty("pricedLines").GetInt32());
        Assert.Equal("700000", overview.GetProperty("purchaseSummary").GetProperty("recordedValue").GetString());
        await Post(scenario.Purchaser, $"/api/farmer-access/links/{accepted.GetProperty("id").GetGuid()}/revoke", Command(new { reason = "Access ended" }, 1));
        var after = await pending.Client.GetFromJsonAsync<JsonElement>("/api/farmer/me/overview");
        Assert.Empty(after.GetProperty("plots").EnumerateArray());
        Assert.Empty(after.GetProperty("procurements").EnumerateArray());
        Assert.Equal("0", after.GetProperty("purchaseSummary").GetProperty("recordedValue").GetString());
    }

    [Fact]
    public async Task Farmer_is_organization_independent_and_cannot_call_staff_or_cost_apis()
    {
        var s=await Setup();var user=await s.Farmer.GetFromJsonAsync<JsonElement>("/api/auth/session");
        Assert.Equal("Farmer",user.GetProperty("role").GetString());Assert.Equal(JsonValueKind.Null,user.GetProperty("organizationId").ValueKind);
        var assignments=await s.Farmer.GetFromJsonAsync<JsonElement>("/api/farmer/me/assignments");Assert.Single(assignments.GetProperty("items").EnumerateArray());
        Assert.True(assignments.GetProperty("items")[0].TryGetProperty("targetMarketId",out _));
        Assert.True(assignments.GetProperty("items")[0].TryGetProperty("commitmentNote",out _));
        var plotSeason=await s.Farmer.GetFromJsonAsync<JsonElement>($"/api/farmer/me/plot-seasons/{s.PlotSeasonId}");
        Assert.True(plotSeason.TryGetProperty("targetMarketName",out _));
        Assert.Equal(HttpStatusCode.Forbidden,(await s.Farmer.GetAsync("/api/farmer-access/links")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await s.Farmer.GetAsync("/api/farmer-spray-reviews")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await s.Farmer.PostAsJsonAsync("/api/spray-declarations",new{})).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await s.Farmer.PostAsJsonAsync("/api/procurements",new{})).StatusCode);
    }
    [Fact]
    public async Task Submit_supplement_accept_and_correction_preserve_attribution_and_exactly_one_official()
    {
        var s=await Setup();var draft=await Post(s.Farmer,"/api/farmer/me/spray-submissions",Command(Input(s.AssignmentId)));
        var id=draft.GetProperty("id").GetGuid();var send=Command(new{},1,Guid.NewGuid());
        var submitted=await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{id}/submit",send);await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{id}/submit",send);
        Assert.Equal(2,submitted.GetProperty("version").GetInt32());
        var needs=await Post(s.Staff,$"/api/farmer-spray-reviews/{id}/decisions",Command(new{action="NEEDS_INFORMATION",reason="Supply product name"},2));
        Assert.Equal("NEEDS_INFORMATION",needs.GetProperty("status").GetString());
        var edit=await s.Farmer.PutAsJsonAsync($"/api/farmer/me/spray-submissions/{id}",Command(Input(s.AssignmentId,"Product A"),3));Assert.Equal(HttpStatusCode.OK,edit.StatusCode);
        var resubmitted=await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{id}/submit",Command(new{},4));Assert.Equal(2,resubmitted.GetProperty("revisionNo").GetInt32());
        var reviewRequest=Command(new{action="ACCEPT_NEW",reason="Received farmer declaration"},5);
        var accepted=await Post(s.Staff,$"/api/farmer-spray-reviews/{id}/decisions",reviewRequest);await Post(s.Staff,$"/api/farmer-spray-reviews/{id}/decisions",reviewRequest);
        var official=accepted.GetProperty("officialDeclarationId").GetGuid();Assert.Equal("ACCEPTED",accepted.GetProperty("status").GetString());
        var correction=await Post(s.Farmer,"/api/farmer/me/spray-correction-requests",Command(new{submissionId=id,reason="Date requires checking"}));Assert.Equal("PENDING",correction.GetProperty("status").GetString());
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1,await db.SprayDeclarations.CountAsync(x=>x.PlotSeasonId==s.PlotSeasonId));
        Assert.Equal(2,await db.Set<FarmerSprayRevision>().CountAsync(x=>x.SubmissionId==id));
        Assert.Equal(official,(await db.Set<FarmerSpraySubmission>().SingleAsync(x=>x.Id==id)).OfficialDeclarationId);
        var e=await db.BusinessEvents.SingleAsync(x=>x.EventType=="SPRAY_DECLARATION_RECORDED"&&x.CompanyId==s.CompanyId);
        using var payload=JsonDocument.Parse(e.Payload);Assert.Equal(s.FarmerUser.Id,payload.RootElement.GetProperty("farmerUserId").GetGuid());
    }
    [Fact]
    public async Task Foreign_company_and_other_farmer_cannot_read_or_review_submission()
    {
        var a=await Setup();var b=await Setup();var draft=await Post(a.Farmer,"/api/farmer/me/spray-submissions",Command(Input(a.AssignmentId)));var id=draft.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound,(await b.Farmer.GetAsync($"/api/farmer/me/spray-submissions/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await b.Staff.GetAsync($"/api/farmer-spray-reviews/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await b.Farmer.PostAsJsonAsync("/api/farmer/me/spray-submissions",Command(Input(a.AssignmentId)))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await b.Staff.PostAsJsonAsync($"/api/farmer-access/links/{a.LinkId}/assignments",Command(new{plotSeasonId=a.PlotSeasonId,startsOn="2020-01-01",endsOn="2035-12-31"}))).StatusCode);
    }
    [Fact]
    public async Task Revocation_takes_effect_immediately_and_blocks_submission_and_history()
    {
        var s=await Setup();var draft=await Post(s.Farmer,"/api/farmer/me/spray-submissions",Command(Input(s.AssignmentId)));var id=draft.GetProperty("id").GetGuid();
        await Post(s.Staff,$"/api/farmer-access/links/{s.LinkId}/revoke",Command(new{reason="Access ended"},1));
        Assert.Equal(HttpStatusCode.NotFound,(await s.Farmer.GetAsync($"/api/farmer/me/spray-submissions/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await s.Farmer.PostAsJsonAsync($"/api/farmer/me/spray-submissions/{id}/submit",Command(new{},1))).StatusCode);
        var list=await s.Farmer.GetFromJsonAsync<JsonElement>("/api/farmer/me/assignments");Assert.Empty(list.GetProperty("items").EnumerateArray());
    }
    [Fact]
    public async Task Wrong_invitee_cannot_accept_and_plaintext_token_is_never_persisted()
    {
        var s=await Setup();var (invitee,session)=await factory.SeedUserAsync(null);var (stranger,otherSession)=await factory.SeedUserAsync(null);
        using var strangerClient=await Client(stranger,otherSession);using var inviteeClient=await Client(invitee,session);
        var invite=await Post(s.Staff,"/api/farmer-access/invitations",Command(new{farmerId=s.FarmerId,email=invitee.Email}));var token=InvitationToken(invitee.Email);
        Assert.Equal(HttpStatusCode.Forbidden,(await strangerClient.PostAsJsonAsync("/api/farmer-access/invitations/accept",Command(new{token}))).StatusCode);
        var command=Command(new{token});await Post(inviteeClient,"/api/farmer-access/invitations/accept",command);await Post(inviteeClient,"/api/farmer-access/invitations/accept",command);
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.DoesNotContain(token,string.Join("\n",await db.BusinessEvents.Where(x=>x.CompanyId==s.CompanyId).Select(x=>x.Payload).ToArrayAsync()));
        var operations = await db.OfflineOperations.Where(x=>x.CompanyId==s.CompanyId)
            .Select(x=>new {x.Payload,x.ResultPayload}).ToArrayAsync();
        Assert.DoesNotContain(token,string.Join("\n",operations.Select(x=>x.Payload+" "+x.ResultPayload)));
    }
    [Fact]
    public async Task Stale_review_and_reusing_operation_with_changed_content_do_not_create_duplicate_official()
    {
        var s=await Setup();var create=Command(Input(s.AssignmentId));var draft=await Post(s.Farmer,"/api/farmer/me/spray-submissions",create);var id=draft.GetProperty("id").GetGuid();
        await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{id}/submit",Command(new{},1));
        Assert.Equal(HttpStatusCode.PreconditionFailed,(await s.Staff.PostAsJsonAsync($"/api/farmer-spray-reviews/{id}/decisions",Command(new{action="ACCEPT_NEW",reason="review"},1))).StatusCode);
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();Assert.Empty(await db.SprayDeclarations.Where(x=>x.PlotSeasonId==s.PlotSeasonId).ToArrayAsync());
    }
    [Fact]
    public async Task Changed_payload_same_operation_conflicts_and_withdrawn_submission_cannot_be_reviewed()
    {
        var s=await Setup();var operation=Guid.NewGuid();var draft=await Post(s.Farmer,"/api/farmer/me/spray-submissions",Command(Input(s.AssignmentId),operation:operation));var id=draft.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict,(await s.Farmer.PostAsJsonAsync("/api/farmer/me/spray-submissions",Command(Input(s.AssignmentId,"Changed product"),operation:operation))).StatusCode);
        await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{id}/withdraw",Command(new{},1));
        Assert.Equal(HttpStatusCode.Conflict,(await s.Staff.PostAsJsonAsync($"/api/farmer-spray-reviews/{id}/decisions",Command(new{action="ACCEPT_NEW",reason="received"},2))).StatusCode);
    }
    [Fact]
    public async Task Linking_duplicate_does_not_create_another_official_and_requires_reason()
    {
        var s=await Setup();
        var d1=await Post(s.Farmer,"/api/farmer/me/spray-submissions",Command(Input(s.AssignmentId)));var id1=d1.GetProperty("id").GetGuid();
        await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{id1}/submit",Command(new{},1));
        var accepted=await Post(s.Staff,$"/api/farmer-spray-reviews/{id1}/decisions",Command(new{action="ACCEPT_NEW",reason="received"},2));var official=accepted.GetProperty("officialDeclarationId").GetGuid();
        var d2=await Post(s.Farmer,"/api/farmer/me/spray-submissions",Command(Input(s.AssignmentId)));var id2=d2.GetProperty("id").GetGuid();
        await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{id2}/submit",Command(new{},1));
        Assert.Equal(HttpStatusCode.BadRequest,(await s.Staff.PostAsJsonAsync($"/api/farmer-spray-reviews/{id2}/decisions",Command(new{action="ACCEPT_NEW"},2))).StatusCode);
        var linked=await Post(s.Staff,$"/api/farmer-spray-reviews/{id2}/decisions",Command(new{action="LINK_EXISTING",reason="Same application entered twice",existingDeclarationId=official},2));
        Assert.Equal(official,linked.GetProperty("officialDeclarationId").GetGuid());
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();Assert.Equal(1,await db.SprayDeclarations.CountAsync(x=>x.PlotSeasonId==s.PlotSeasonId));
    }
    [Fact]
    public async Task Same_day_different_product_is_not_suggested_as_a_duplicate()
    {
        var s=await Setup();
        var first=await Post(s.Farmer,"/api/farmer/me/spray-submissions",Command(Input(s.AssignmentId,"Product A")));
        var firstId=first.GetProperty("id").GetGuid();
        await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{firstId}/submit",Command(new{},1));
        await Post(s.Staff,$"/api/farmer-spray-reviews/{firstId}/decisions",Command(new{action="ACCEPT_NEW"},2));
        var second=await Post(s.Farmer,"/api/farmer/me/spray-submissions",Command(Input(s.AssignmentId,"Product B")));
        var secondId=second.GetProperty("id").GetGuid();
        await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{secondId}/submit",Command(new{},1));
        var detail=await s.Staff.GetFromJsonAsync<JsonElement>($"/api/farmer-spray-reviews/{secondId}");
        Assert.Empty(detail.GetProperty("candidates").EnumerateArray());
        await Post(s.Staff,$"/api/farmer-spray-reviews/{secondId}/decisions",Command(new{action="ACCEPT_NEW"},2));
        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2,await db.SprayDeclarations.CountAsync(x=>x.PlotSeasonId==s.PlotSeasonId));
    }
    [Fact]
    public async Task Revoked_invitation_cannot_be_accepted_and_future_application_is_rejected()
    {
        var s=await Setup();var (u,session)=await factory.SeedUserAsync(null);using var client=await Client(u,session);
        var invite=await Post(s.Staff,"/api/farmer-access/invitations",Command(new{farmerId=s.FarmerId,email=u.Email}));
        await Post(s.Staff,$"/api/farmer-access/invitations/{invite.GetProperty("id").GetGuid()}/revoke",Command(new{reason="Wrong contact"}));
        Assert.Equal(HttpStatusCode.Conflict,(await client.PostAsJsonAsync("/api/farmer-access/invitations/accept",Command(new{token=InvitationToken(u.Email)}))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await s.Farmer.PostAsJsonAsync("/api/farmer/me/spray-submissions",Command(new{assignmentId=s.AssignmentId,appliedOn="2099-01-01",items=new[]{new{productName="Product"}}}))).StatusCode);
    }
    [Fact]
    public async Task Same_farmer_account_can_hold_explicit_links_to_two_companies_without_staff_tenant_access()
    {
        var a=await Setup();var b=await Setup();
        var invitation=await Post(b.Staff,"/api/farmer-access/invitations",Command(new{farmerId=b.FarmerId,email=a.FarmerUser.Email}));
        await Post(a.Farmer,"/api/farmer-access/invitations/accept",Command(new{token=InvitationToken(a.FarmerUser.Email)}));
        var rows=await a.Farmer.GetFromJsonAsync<JsonElement>("/api/farmer/me/assignments");Assert.Equal(2,rows.GetProperty("items").GetArrayLength());
        var companies=rows.GetProperty("items").EnumerateArray().Select(x=>x.GetProperty("companyId").GetGuid()).ToArray();Assert.Contains(a.CompanyId,companies);Assert.Contains(b.CompanyId,companies);
        Assert.Equal(HttpStatusCode.Forbidden,(await a.Farmer.GetAsync("/api/plot-seasons")).StatusCode);
        await Post(a.Staff,$"/api/farmer-access/links/{a.LinkId}/revoke",Command(new{reason="Ended A relationship"},1));
        var remaining=await a.Farmer.GetFromJsonAsync<JsonElement>("/api/farmer/me/assignments");Assert.Single(remaining.GetProperty("items").EnumerateArray());Assert.Equal(b.CompanyId,remaining.GetProperty("items")[0].GetProperty("companyId").GetGuid());
    }
    [Fact]
    public async Task Concurrent_review_retry_creates_one_official_and_revision_history_rejects_updates()
    {
        var s=await Setup();var draft=await Post(s.Farmer,"/api/farmer/me/spray-submissions",Command(Input(s.AssignmentId)));var id=draft.GetProperty("id").GetGuid();
        await Post(s.Farmer,$"/api/farmer/me/spray-submissions/{id}/submit",Command(new{},1));
        var command=Command(new{action="ACCEPT_NEW",reason="Received"},2);var responses=await Task.WhenAll(
            s.Staff.PostAsJsonAsync($"/api/farmer-spray-reviews/{id}/decisions",command),s.Staff.PostAsJsonAsync($"/api/farmer-spray-reviews/{id}/decisions",command));
        Assert.All(responses,r=>Assert.Equal(HttpStatusCode.OK,r.StatusCode));
        using(var scope=factory.Services.CreateScope())
        {var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();Assert.Equal(1,await db.SprayDeclarations.CountAsync(x=>x.PlotSeasonId==s.PlotSeasonId));}
        await using var connection=new Npgsql.NpgsqlConnection(factory.OwnerConnectionString);await connection.OpenAsync();
        await using var update=new Npgsql.NpgsqlCommand("UPDATE grainledger.capture_farmer_spray_submission_revisions SET payload='{}'::jsonb WHERE submission_id=$1",connection);update.Parameters.AddWithValue(id);
        var error=await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>update.ExecuteNonQueryAsync());Assert.Equal("23514",error.SqlState);
    }
}
