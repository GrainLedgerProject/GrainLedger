using GrainLedger.Api.Data;
using System.Text.Json;
using System.Net.Http.Json;
using GrainLedger.Api.Features.Identity;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Exports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.Extensions.Logging.Console;
using Xunit;

namespace GrainLedger.Api.IntegrationTests;

public sealed class BrowserWorkflowHost
{
    [Fact]
    public async Task Serve_real_cookie_sessions_for_browser_workflow()
    {
        var sessionFile = Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_SESSION_FILE");
        if (string.IsNullOrWhiteSpace(sessionFile)) return;
        var webRoot = Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_UI_DIST");
        var apiPort = Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_API_PORT") ??
            Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_PORT") ?? "5080";
        var webPort = Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_WEB_PORT") ?? "5173";
        var apiOrigin = new Uri(Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_API_URL") ?? $"http://localhost:{apiPort}");
        var uiOrigin = new Uri(Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_UI_URL") ?? $"http://localhost:{webPort}");
        if (new[] { apiOrigin, uiOrigin }.Any(uri => !uri.IsLoopback || uri.Scheme != "http" || uri.AbsolutePath != "/" || uri.Query != "" || uri.Fragment != ""))
            throw new InvalidOperationException("Browser test origins must be loopback HTTP origins.");
        var apiUrl = apiOrigin.GetLeftPart(UriPartial.Authority);
        var uiUrl = string.IsNullOrWhiteSpace(webRoot) ? uiOrigin.GetLeftPart(UriPartial.Authority) : apiUrl;
        // Long-running test output can fill runner pipes; console overflow must not block HTTP requests.
        var review = Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_REVIEW") == "true";
        var factory = new ApiFactory
        {
            BrowserCookies = true,
            IsolatedContainer = review,
            StablePortForRestart = review,
            ConfigureTestServices = services => services.PostConfigure<ConsoleLoggerOptions>(
                options => options.QueueFullMode = ConsoleLoggerQueueFullMode.DropWrite)
        };
        await factory.InitializeAsync();
        // Synthetic password account only in the disposable browser-test database.
        using (var client = factory.CreateClient())
        {
            const string email = "browser-password@example.com";
            var registration = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "BrowserPass!123", displayName = "Browser Password User" });
            registration.EnsureSuccessStatusCode();
            var pending = (await registration.Content.ReadFromJsonAsync<RegistrationPendingDto>())!;
            var verification = await client.PostAsJsonAsync("/api/auth/verify-email", new { email, registrationId = pending.RegistrationId, otp = factory.Email.VerificationCode(email) });
            verification.EnsureSuccessStatusCode();
        }
        using var scenario = await LedgerScenario.CreateAsync(factory);
        var (exportUser, exportSession) = await factory.SeedUserAsync(Roles.ExportStaff, scenario.OwnerId);
        var exportClient = factory.CreateRealCookieClient(exportUser, exportSession);
        await LedgerScenario.CsrfAsync(exportClient);
        scenario.Accounts.Add("export", (exportUser, exportSession, exportClient));
        var received = await scenario.ReceiptAsync("10");
        var traceSourceLotId = LedgerScenario.Lots(received)[0];
        var processed = await scenario.CommitAsync(await scenario.DraftAsync("DRYING", [(traceSourceLotId, "10")], [("DRIED_PADDY", "8")], "2"));
        var traceOutputLotId = LedgerScenario.Output(processed);
        var pendingReceipt = await LedgerScenario.SendAsync(scenario.Purchaser, HttpMethod.Post, "/api/procurements", scenario.ReceiptBody(Guid.NewGuid(), ["12", "8"]));
        using (var scope = factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            catalog.AddRange(new Market { Id = Guid.NewGuid(), Code = "DEMO-EU", Name = "Browser test market" },
                new Commodity { Id = Guid.NewGuid(), Code = "RICE", Name = "Rice" },
                new QualityAttribute { Id = Guid.NewGuid(), Code = "MOISTURE", Name = "Moisture", Unit = "%" });
            await catalog.SaveChangesAsync();
        }
        async Task<string> StockSnapshotAsync()
        {
            await using var connection = new NpgsqlConnection(factory.OwnerConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT jsonb_build_object('positions', (SELECT count(*) FROM grainledger.ledger_positions),
                    'massKg', (SELECT coalesce(sum(quantity_kg),0) FROM grainledger.ledger_positions),
                    'postings', (SELECT count(*) FROM grainledger.ledger_postings))::text
                """, connection);
            return (string)(await command.ExecuteScalarAsync())!;
        }
        var stockBefore = await StockSnapshotAsync();
        var corruptNextExportResponse = 0;
        var residue = await ResidueScenario.CreateAsync(scenario);
        var first = await LabReportTests.SampleAsync(scenario, await scenario.ReceiptAsync("60"));
        var second = await LabReportTests.SampleAsync(scenario, await scenario.ReceiptAsync("40"));
        var firstReport = await residue.ReportAsync(first);
        var lateReport = await residue.ReportAsync(second, [residue.Result("0.55", "±0.25")], confirm: false);
        await residue.BlendCompatibilityAsync("HEAD_RICE");
        var driedFirst = LedgerScenario.Output(await scenario.CommitAsync(await scenario.DraftAsync(
            "DRYING", [(first.LotId, "60")], [("DRIED_PADDY", "60")])));
        var driedSecond = LedgerScenario.Output(await scenario.CommitAsync(await scenario.DraftAsync(
            "DRYING", [(second.LotId, "40")], [("DRIED_PADDY", "40")])));
        var headFirst = LedgerScenario.Output(await scenario.CommitAsync(await scenario.DraftAsync(
            "MILLING", [(driedFirst, "60")], [("HEAD_RICE", "60")])));
        var headSecond = LedgerScenario.Output(await scenario.CommitAsync(await scenario.DraftAsync(
            "MILLING", [(driedSecond, "40")], [("HEAD_RICE", "40")])));
        var blended = LedgerScenario.Output(await scenario.CommitAsync(await scenario.DraftAsync(
            "BLENDING", [(headFirst, "60"), (headSecond, "40")], [("BLENDED_RICE", "100")])));
        var mixedLocation = await residue.MixedLocationAsync();
        await scenario.TransferAsync(blended, "100", to: mixedLocation);
        var (pool, revision) = await residue.PoolAsync(mixedLocation);
        var aliquot = await residue.WithdrawAsync(mixedLocation, pool, revision, "25");
        var (remainder, _) = await residue.PoolAsync(mixedLocation);
        var initialEvaluation = await residue.EvaluateAsync(aliquot);
        var companyPolicy = await ResidueScenario.CreateAsync(scenario);
        var policySample = await LabReportTests.SampleAsync(scenario, await scenario.ReceiptAsync("10"));
        var policyReport = await companyPolicy.ReportAsync(policySample, [companyPolicy.Result(uncertainty: null)]);
        var relativeRule = companyPolicy.RuleBody("NUMERIC_RELATIVE_UNCERTAINTY");
        var relativeRuleId = await companyPolicy.PublishRuleAsync(relativeRule, adopt: false);
        var beforeAdoption = await companyPolicy.EvaluateAsync(policySample.LotId);
        var reviewSamples = new[]
        {
            await LabReportTests.SampleAsync(scenario, await scenario.ReceiptAsync("10")),
            await LabReportTests.SampleAsync(scenario, await scenario.ReceiptAsync("10"))
        };
        var reviewRequest = LabReportTests.ReportRequest(reviewSamples.Select(sample =>
            LabReportTests.ResultSet(sample, [companyPolicy.Result(uncertainty: null)])).ToArray());
        var reviewReportId = LabReportTests.EntityId(reviewRequest);
        await LedgerScenario.SendAsync(scenario.Customer, HttpMethod.Post, "/api/lab-reports", reviewRequest);
        var reviewReport = await LedgerScenario.GetAsync(scenario.Customer, $"/api/lab-reports/{reviewReportId}");
        await LedgerScenario.SendAsync(scenario.Customer, HttpMethod.Post, $"/api/lab-reports/{reviewReportId}/confirm",
            LabReportTests.ConfirmRequest(reviewReport, reviewSamples));
        var normalizedSample = await LabReportTests.SampleAsync(scenario, await scenario.ReceiptAsync("10"));
        var normalizedReport = await companyPolicy.ReportAsync(normalizedSample,
            [companyPolicy.Result("150", uncertainty: null, unit: "µg/kg", lod: "10", loq: "20"),
             companyPolicy.Result("0.2", uncertainty: null, substanceId: companyPolicy.OtherSubstanceId)], confirm: false);
        var latePublished = false;
        using var lateGate = new SemaphoreSlim(1, 1);
        // Reproducible custody trace fixture; all writes stay in this disposable database.
        var traceMixedLocation = Guid.NewGuid();
        await LedgerScenario.SendAsync(scenario.Admin, HttpMethod.Post, "/api/ledger/locations", new
        { id = traceMixedLocation, facilityId = scenario.FacilityId, name = "Trace mixed store", kind = "STORE", mixedBulk = true });
        await LedgerScenario.SendAsync(scenario.Admin, HttpMethod.Post, "/api/ledger/mixed-bulk-policies", new
        {
            id = Guid.NewGuid(), locationId = traceMixedLocation, ownerId = scenario.OwnerId, commodityId = scenario.CommodityId,
            stage = "RAW_PADDY", productIdentity = "RAW_PADDY", effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1),
            evidenceId = scenario.EvidenceId, identityScopeConfirmed = true
        });
        var mixedReceipt = await LedgerScenario.SendAsync(scenario.Purchaser, HttpMethod.Post, "/api/procurements",
            scenario.ReceiptBody(Guid.NewGuid(), ["10"], traceMixedLocation));
        await scenario.ConfirmArrivalAsync(mixedReceipt);
        var mixedRoot = LedgerScenario.Lots(mixedReceipt)[0];
        var traceSource = await scenario.Purchaser.GetFromJsonAsync<GrainLedger.Api.Features.Capture.SourceLotResponse>(
            $"/api/source-lots/{mixedReceipt.GetProperty("items")[0].GetProperty("sourceLotId").GetGuid()}");
        var mixedPool = traceSource!.CurrentStock.Single().CurrentStockLotId;
        await scenario.HoldAsync(mixedRoot);
        using var containerExecution = Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_CONTAINER_EXECUTION") == "true"
            ? await ContainerExecutionScenario.CreateAsync(factory, preBlended: true, distinctFarmers: review) : null;
        if (containerExecution is not null)
        {
            var (containerUser, containerSession) = await factory.SeedUserAsync(Roles.ExportStaff, containerExecution.Stock.OwnerId);
            var containerClient = factory.CreateRealCookieClient(containerUser, containerSession);
            scenario.Accounts.Add("containerExport", (containerUser, containerSession, containerClient));
            scenario.Accounts.Add("containerCustomer", containerExecution.Stock.Accounts["customer"]);
        }
        using var containerProduction = Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_CONTAINER_PRODUCTION") == "true"
            ? await ContainerExecutionScenario.CreateAsync(factory, production: true) : null;
        if (containerProduction is not null)
        {
            var (productionUser, productionSession) = await factory.SeedUserAsync(Roles.ExportStaff, containerProduction.Stock.OwnerId);
            scenario.Accounts.Add("productionExport", (productionUser, productionSession, factory.CreateRealCookieClient(productionUser, productionSession)));
            scenario.Accounts.Add("productionOperator", containerProduction.Stock.Accounts["operator"]);
            scenario.Accounts.Add("productionCustomer", containerProduction.Stock.Accounts["customer"]);
            scenario.Accounts.Add("productionManager", containerProduction.Stock.Accounts["manager"]);
        }
        var workflowEnabled = Environment.GetEnvironmentVariable("GRAINLEDGER_BROWSER_CONTAINER_WORKFLOW") == "true";
        using var workflowDirect = workflowEnabled ? await ContainerExecutionScenario.CreateAsync(factory) : null;
        using var workflowPool = workflowEnabled ? await ContainerExecutionScenario.CreateAsync(factory, preBlended: true, mixedStock: true, baggingRule: true) : null;
        Guid? workflowLegacy = null;
        if (workflowDirect is not null)
        {
            var retained = await ContainerRetainedTraceFixture.SeedAsync(factory, workflowDirect, Guid.NewGuid(), 10m, 1,
                JsonSerializer.SerializeToElement(new { assessmentStatus = "INCOMPLETE", legacySyntheticHistory = true }), legacyWithoutCapture: true);
            workflowLegacy = retained[0];
            scenario.Accounts.Add("workflowPeerCustomer", workflowDirect.Stock.Accounts["foreignCustomer"]);
            var (peerUser, peerSession) = await factory.SeedUserAsync(Roles.ExportStaff, workflowDirect.Stock.ForeignOwnerId);
            scenario.Accounts.Add("workflowPeerExport", (peerUser, peerSession, factory.CreateRealCookieClient(peerUser, peerSession)));
        }
        var workflowExpiry = DateTimeOffset.UtcNow.AddMinutes(2);
        using var workflowMrlExpiry = workflowEnabled ? await ContainerExecutionScenario.CreateAsync(factory, mrlExpiresAt: workflowExpiry) : null;
        using var workflowPolicyExpiry = workflowEnabled ? await ContainerExecutionScenario.CreateAsync(factory, policyExpiresAt: workflowExpiry) : null;
        JsonElement? workflowMrlBefore = null, workflowPolicyBefore = null;
        if (workflowMrlExpiry is not null)
        {
            await workflowMrlExpiry.Post("loads", workflowMrlExpiry.Load(1, "4"));
            workflowMrlBefore = await workflowMrlExpiry.Detail();
        }
        if (workflowPolicyExpiry is not null)
        {
            var loaded = await workflowPolicyExpiry.Post("loads", workflowPolicyExpiry.Load(1, "10"));
            await workflowPolicyExpiry.Post("metadata", new GrainLedger.Api.Features.Exports.ContainerMetadataRequest(Guid.NewGuid(), loaded.GetProperty("version").GetInt32(), "SYNTHETIC-EXPIRY", "SYNTHETIC-SEAL"));
            workflowPolicyBefore = await workflowPolicyExpiry.Detail();
        }
        foreach (var (label, fixture) in new[] { ("workflowDirect", workflowDirect), ("workflowPool", workflowPool), ("workflowMrl", workflowMrlExpiry), ("workflowPolicy", workflowPolicyExpiry) })
        {
            if (fixture is null) continue;
            var (workflowUser, workflowSession) = await factory.SeedUserAsync(Roles.ExportStaff, fixture.Stock.OwnerId);
            scenario.Accounts.Add(label + "Export", (workflowUser, workflowSession, factory.CreateRealCookieClient(workflowUser, workflowSession)));
            scenario.Accounts.Add(label + "Customer", fixture.Stock.Accounts["customer"]);
            scenario.Accounts.Add(label + "Operator", fixture.Stock.Accounts["operator"]);
            scenario.Accounts.Add(label + "Manager", fixture.Stock.Accounts["manager"]);
        }
        using var missingLab = review ? await ContainerExecutionScenario.CreateAsync(factory, production: true, keepLabMissing: true) : null;
        object? reviewInputs = null;
        if (missingLab is not null)
        {
            var (staff, session) = await factory.SeedUserAsync(Roles.ExportStaff, missingLab.Stock.OwnerId);
            scenario.Accounts.Add("missingLabExport", (staff, session, factory.CreateRealCookieClient(staff, session)));
            const string settings = "/api/ledger/receiving-thresholds";
            var current = (await LedgerScenario.GetAsync(scenario.Admin, settings)).GetProperty("systemDefault");
            await LedgerScenario.SendAsync(scenario.Admin, HttpMethod.Put, settings + "/default", new
            {
                percentage = "2", version = current.GetProperty("version").GetGuid(), reason = "Isolated receiving review"
            });
            var drying = new List<object>();
            foreach (var loss in new[] { "100", "101" })
            {
                var receipt = await scenario.ReceiptAsync("1000");
                var lotId = LedgerScenario.Lots(receipt)[0];
                var draft = await scenario.DraftAsync("DRYING", [(lotId, "1000")], [("DRIED_PADDY", "900")], loss);
                drying.Add(new { receiptId = receipt.GetProperty("id"), lotId, draftId = draft.GetProperty("id"), loss });
            }
            var pending = await LedgerScenario.SendAsync(scenario.Purchaser, HttpMethod.Post, "/api/procurements",
                scenario.ReceiptBody(Guid.NewGuid(), ["1000"]));
            if (containerExecution is not null)
            {
                await containerExecution.Post("loads", containerExecution.Load(1, "10"));
                scenario.Accounts.Add("tracePurchaser", containerExecution.Stock.Accounts["purchaser"]);
            }
            reviewInputs = new
            {
                missingLab = new { missingLab.ContainerId, missingLab.PlanId, missingLab.Stock.FacilityId },
                drying, measurement = LedgerScenario.MeasurementBody(pending, actual: ["900"]),
                pendingId = pending.GetProperty("id"), scenario.EvidenceId,
                tracePlotSeasonId = containerExecution?.Stock.PlotSeasonId
            };
        }
        var accounts = new Dictionary<string, object>();
        foreach (var (label, account) in scenario.Accounts)
        {
            var cookie = factory.ProtectSessionCookie(account.User, account.Session);
            accounts[label] = new
            {
                userId = account.User.Id, organizationId = account.User.OrganizationId, role = account.User.Role,
                loginUrl = $"{apiUrl}/__browser/session/{label}",
                cookie = new { name = cookie.Name, value = cookie.Value, domain = apiOrigin.Host, path = "/", httpOnly = true, secure = false, sameSite = "Lax" }
            };
        }
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing", WebRootPath = webRoot });
        builder.WebHost.UseUrls(apiUrl);
        builder.Services.PostConfigure<ConsoleLoggerOptions>(
            options => options.QueueFullMode = ConsoleLoggerQueueFullMode.DropWrite);
        await using var bridge = builder.Build();
        if (!string.IsNullOrWhiteSpace(webRoot)) { bridge.UseDefaultFiles(); bridge.UseStaticFiles(); }
        using var upstream = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false
        });
        bridge.Run(async context =>
        {
            // Provisioning belongs only to this loopback test bridge, never production API.
            if (context.Request.Path == "/__browser/corrupt-next-export-response" && HttpMethods.IsPost(context.Request.Method))
            {
                Interlocked.Exchange(ref corruptNextExportResponse, 1);
                context.Response.StatusCode = 204;
                return;
            }
            if (context.Request.Path == "/__browser/export-check" && HttpMethods.IsGet(context.Request.Method))
            {
                using var scope = factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await context.Response.WriteAsJsonAsync(new
                {
                    stockUnchanged = stockBefore == await StockSnapshotAsync(),
                    stock = JsonSerializer.Deserialize<JsonElement>(stockBefore),
                    orders = await db.Orders.AsNoTracking().Where(x => x.CompanyId == scenario.OwnerId)
                        .Select(x => new { x.Code, x.Version, x.RequiredMassKg, x.CurrentSpecificationVersion }).ToArrayAsync(),
                    containerCount = await db.Containers.CountAsync(x => x.CompanyId == scenario.OwnerId),
                    eventCount = await db.Events.CountAsync(x => x.CompanyId == scenario.OwnerId)
                });
                return;
            }
            if (context.Request.Path == "/__browser/residue-bounds")
            {
                if (!HttpMethods.IsGet(context.Request.Method)) { context.Response.StatusCode = 405; return; }
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.WriteAsync($"""
                    <!doctype html><html lang="en"><meta name="viewport" content="width=device-width,initial-scale=1">
                    <title>Synthetic residue bounds browser scenario</title><main><h1>SYNTHETIC RESIDUE BOUNDS — isolated database only</h1>
                    <p>Not operational scientific approval or compliance. Source 60 kg [0.1,0.2] + source 40 kg [0.3,0.8],
                    drying factor 1, milling factor 0.5, blend/pool factors 1. Expected fresh interval [0.09,0.22] mg/kg.</p>
                    <p>Second report starts pending. Initial snapshot stays unresolved after late evidence.</p>
                    <ul><li><a href="{uiUrl}/ledger/lots/{aliquot}">Aliquot {aliquot}</a></li>
                    <li><a href="{uiUrl}/ledger/lots/{remainder}">Remainder {remainder}</a></li>
                    <li><a href="{uiUrl}/ledger/lots/{blended}">Exhausted blend {blended}</a></li>
                    <li><a href="{uiUrl}/ledger/lots/{first.LotId}">Exhausted source {first.LotId}</a></li>
                    <li>Initial evaluation: {initialEvaluation.GetProperty("id").GetGuid()}</li></ul>
                    <form method="post" action="/__browser/residue-bounds/late-evidence"><button>Confirm late evidence through real API</button></form>
                    <p><a href="/__browser/session/customer">Open customer workspace</a> ·
                    <a href="/__browser/session/operator">Open assigned operator</a> ·
                    <a href="/__browser/session/foreignCustomer">Open foreign customer (denied lot)</a></p></main></html>
                    """);
                return;
            }
            if (context.Request.Path == "/__browser/residue-bounds/late-evidence")
            {
                if (!HttpMethods.IsPost(context.Request.Method)) { context.Response.StatusCode = 405; return; }
                await lateGate.WaitAsync(context.RequestAborted);
                try
                {
                    if (!latePublished)
                    {
                        var packs = await LedgerScenario.GetAsync(scenario.Customer, "/api/residue-packs");
                        var adoptions = await LedgerScenario.GetAsync(scenario.Customer, "/api/residue-pack-adoptions");
                        var adopted = adoptions.GetProperty("items").EnumerateArray()
                            .Select(x => x.GetProperty("packCode").GetString()).ToHashSet(StringComparer.Ordinal);
                        residue.ProfileCode = packs.GetProperty("items").EnumerateArray()
                            .Where(pk => adopted.Contains(pk.GetProperty("code").GetString()) &&
                                pk.GetProperty("factors").EnumerateArray().Any(f => f.GetProperty("substanceId").GetGuid() == residue.SubstanceId))
                            .Select(pk => pk.GetProperty("code").GetString()).Distinct().Single();
                        await LedgerScenario.SendAsync(scenario.Customer, HttpMethod.Post,
                            $"/api/lab-reports/{lateReport.ReportId}/confirm", LabReportTests.ConfirmRequest(lateReport.Report, second));
                        await residue.SelectAsync(second, lateReport.Report, "0.25");
                        latePublished = true;
                    }
                }
                finally { lateGate.Release(); }
                context.Response.Redirect($"{uiUrl}/ledger/lots/{aliquot}");
                return;
            }
            if (context.Request.Path.StartsWithSegments("/__browser/session", out var remaining))
            {
                if (!HttpMethods.IsGet(context.Request.Method)) { context.Response.StatusCode = 405; return; }
                var label = remaining.Value?.Trim('/');
                context.Response.Cookies.Delete("GrainLedger.Session", new CookieOptions { Path = "/" });
                context.Response.Cookies.Delete("GrainLedger.Csrf", new CookieOptions { Path = "/" });
                if (label != "anonymous")
                {
                    if (label is null || !scenario.Accounts.TryGetValue(label, out var account)) { context.Response.StatusCode = 404; return; }
                    var session = await factory.SeedSessionAsync(account.User);
                    var cookie = factory.ProtectSessionCookie(account.User, session);
                    context.Response.Cookies.Append(cookie.Name, cookie.Value, new CookieOptions
                    {
                        HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = false, Path = "/",
                        Expires = session.ExpiresAt
                    });
                }
                context.Response.Redirect(uiUrl);
                return;
            }
            if (!string.IsNullOrWhiteSpace(webRoot) && HttpMethods.IsGet(context.Request.Method) &&
                !context.Request.Path.StartsWithSegments("/api") && !context.Request.Path.StartsWithSegments("/signin-google"))
            {
                context.Response.ContentType = "text/html";
                await context.Response.SendFileAsync(Path.Combine(webRoot, "index.html"));
                return;
            }
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), context.Request.Path + context.Request.QueryString);
            if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
                request.Content = new StreamContent(context.Request.Body);
            foreach (var header in context.Request.Headers)
            {
                if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                    request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
            using var response = await upstream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            if (response.IsSuccessStatusCode && context.Request.Path.StartsWithSegments("/api/export-orders") &&
                !HttpMethods.IsGet(context.Request.Method) && Interlocked.Exchange(ref corruptNextExportResponse, 0) == 1)
            {
                context.Response.ContentType = "application/json";
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.WriteAsync("{\"id\":");
                return;
            }
            foreach (var header in response.Headers.Concat(response.Content.Headers))
                if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) context.Response.Headers[header.Key] = header.Value.ToArray();
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        });
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var file = new FileStream(sessionFile, options))
            await JsonSerializer.SerializeAsync(file, new
            {
                api = apiUrl, ui = uiUrl, isolatedTestData = true,
                customerOrganizationId = scenario.OwnerId, foreignCustomerOrganizationId = scenario.ForeignOwnerId,
                facilityId = scenario.FacilityId, foreignFacilityId = scenario.ForeignFacilityId,
                locationId = scenario.LocationId, secondLocationId = scenario.SecondLocationId,
                isolationLocationId = scenario.IsolationLocationId, foreignLocationId = scenario.ForeignLocationId,
                equipmentId = scenario.EquipmentId, commodityId = scenario.CommodityId, catalogCommodityId = scenario.CatalogCommodityId,
                farmerId = scenario.FarmerId, seasonId = scenario.SeasonId, plotSeasonId = scenario.PlotSeasonId,
                residueBounds = new
                {
                    synthetic = true, substanceId = residue.SubstanceId, uncoveredSubstanceId = residue.OtherSubstanceId,
                    sourceLotIds = new[] { first.LotId, second.LotId }, sourceIds = new[] { first.SourceLotId, second.SourceLotId },
                    driedLotIds = new[] { driedFirst, driedSecond }, headLotIds = new[] { headFirst, headSecond },
                    blendedLotId = blended, poolLotId = pool, aliquotLotId = aliquot, remainderLotId = remainder,
                    mixedLocationId = mixedLocation, firstReportId = firstReport.ReportId, lateReportId = lateReport.ReportId,
                    initialEvaluationId = initialEvaluation.GetProperty("id").GetGuid(),
                    aliquotUrl = $"{uiUrl}/ledger/lots/{aliquot}",
                    remainderUrl = $"{uiUrl}/ledger/lots/{remainder}",
                    exhaustedSourceUrl = $"{uiUrl}/ledger/lots/{first.LotId}",
                    actionsUrl = $"{apiUrl}/__browser/residue-bounds",
                    lateEvidenceAction = $"POST {apiUrl}/__browser/residue-bounds/late-evidence",
                    expectedFreshLower = "0.09", expectedFreshUpper = "0.22", unit = "mg/kg"
                },
                companyPolicy = new
                {
                    synthetic = true, substanceId = companyPolicy.SubstanceId,
                    lotId = policySample.LotId, sourceId = policySample.SourceLotId,
                    reportId = policyReport.ReportId, packId = relativeRuleId, ruleId = relativeRuleId,
                    ruleCode = relativeRule["code"]!.GetValue<string>(),
                    initialEvaluationId = beforeAdoption.GetProperty("id").GetGuid(),
                    lotUrl = $"{uiUrl}/ledger/lots/{policySample.LotId}",
                    expectedDefaultLower = "0.135", expectedDefaultUpper = "0.165",
                    expectedOverrideLower = "0.12", expectedOverrideUpper = "0.18",
                    reviewReportId,
                    reviewLotIds = reviewSamples.Select(sample => sample.LotId).ToArray(),
                    reviewSampleIds = reviewSamples.Select(sample => sample.Id).ToArray(),
                    normalizedReportId = normalizedReport.ReportId,
                    normalizedLotId = normalizedSample.LotId,
                    normalizedSampleId = normalizedSample.Id,
                    uncoveredSubstanceId = companyPolicy.OtherSubstanceId
                },
                evidenceId = scenario.EvidenceId, pendingProcurementId = pendingReceipt.GetProperty("id").GetGuid(),
                containerWorkflow = workflowDirect is null || workflowPool is null ? null : new
                {
                    direct = new { id = workflowDirect.ContainerId, proposalId = workflowDirect.ProposalId, lotId = workflowDirect.LotId, facilityId = workflowDirect.Stock.FacilityId,
                        qualityAttributeId = workflowDirect.QualityAttributeId, evidenceId = workflowDirect.Stock.EvidenceId, locationId = workflowDirect.LoadingLocationId, uiUrl = $"{uiUrl}/export/containers/{workflowDirect.ContainerId}" },
                    pool = new { id = workflowPool.ContainerId, proposalId = workflowPool.ProposalId, lotId = workflowPool.LotId, facilityId = workflowPool.Stock.FacilityId,
                        qualityAttributeId = workflowPool.QualityAttributeId, evidenceId = workflowPool.Stock.EvidenceId, locationId = workflowPool.LoadingLocationId,
                        destinationLocationId = workflowPool.Stock.SecondLocationId, equipmentId = workflowPool.Stock.EquipmentId, uiUrl = $"{uiUrl}/export/containers/{workflowPool.ContainerId}" },
                    legacy = new { id = workflowLegacy, uiUrl = $"{uiUrl}/export/containers/{workflowLegacy}" },
                    expiryAt = workflowExpiry, mrl = new { id = workflowMrlExpiry?.ContainerId, before = workflowMrlBefore?.GetProperty("readiness") },
                    policy = new { id = workflowPolicyExpiry?.ContainerId, before = workflowPolicyBefore?.GetProperty("readiness") }
                },
                containerProduction = containerProduction is null ? null : new {
                    id = containerProduction.ContainerId, proposalId = containerProduction.ProposalId,
                    facilityId = containerProduction.Stock.FacilityId, locationId = containerProduction.Stock.SecondLocationId,
                    equipmentId = containerProduction.Stock.EquipmentId, qualityAttributeId = containerProduction.QualityAttributeId, evidenceId = containerProduction.Stock.EvidenceId,
                    uiUrl = $"{uiUrl}/export/containers/{containerProduction.ContainerId}"
                },
                containerExecution = containerExecution is null ? null : new {
                    id = containerExecution.ContainerId, route = containerExecution.Route, proposalId = containerExecution.ProposalId,
                    lotId = containerExecution.LotId, locationId = containerExecution.Stock.LocationId,
                    sourceId = containerExecution.SourceId, uiUrl = $"{uiUrl}/export/containers/{containerExecution.ContainerId}"
                },
                traceSourceLotId, traceOutputLotId, mixedRoot, mixedPool, reviewInputs, accounts
            }, new JsonSerializerOptions { WriteIndented = true });
        try { await bridge.StartAsync(); await bridge.WaitForShutdownAsync(); }
        finally { File.Delete(sessionFile); await factory.DisposeAsync(); }
    }
}
