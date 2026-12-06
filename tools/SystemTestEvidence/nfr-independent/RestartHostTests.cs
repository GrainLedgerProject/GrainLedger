using System.Net;
using System.Net.Http.Json;
using GrainLedger.Api.IntegrationTests;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Xunit;

public sealed class RestartHostTests
{
    [Fact]
    public async Task Receipt_replay_after_independent_host_recreation()
    {
        var f = new ApiFactory();
        await f.InitializeAsync();
        try
        {
            using var s = await LedgerScenario.CreateAsync(f);
            var (user, session, _) = s.Accounts["purchaser"];
            var cookie = f.ProtectSessionCookie(user, session);
            var body = s.ReceiptBody(Guid.NewGuid(), ["17", "8"]);
            async Task<HttpClient> Client(WebApplicationFactory<Program> host)
            {
                var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true });
                client.DefaultRequestHeaders.Add("Cookie", $"{cookie.Name}={cookie.Value}");
                await LedgerScenario.CsrfAsync(client);
                return client;
            }
            string first;
            using (var host = f.WithWebHostBuilder(_ => { }))
            using (var c = await Client(host))
            using (var response = await c.PostAsJsonAsync("/api/procurements", body))
            {
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                first = (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("eventId").GetString()!;
            }
            using (var host = f.WithWebHostBuilder(_ => { }))
            using (var c = await Client(host))
            using (var response = await c.PostAsJsonAsync("/api/procurements", body))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(first, (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("eventId").GetString());
            }
            await using var db = new NpgsqlConnection(f.OwnerConnectionString);
            await db.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM grainledger.capture_offline_operations WHERE applied_event_id=@id", db);
            cmd.Parameters.AddWithValue("id", Guid.Parse(first));
            Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
        }
        finally { await f.DisposeAsync(); }
    }
}
