using System.Collections.Generic;
using System.Net.Sockets;
using System.Security.Claims;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using GrainLedger.Api.Data;
using GrainLedger.Api.Features.Identity;
using GrainLedger.Api.Features.Ledger;
using GrainLedger.Api.Features.Capture;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Exports;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace GrainLedger.Api.IntegrationTests;

public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private static readonly HashSet<int> ReservedHostPorts = [];
    private static readonly SemaphoreSlim SharedClusterInitLock = new(1, 1);
    private static readonly SemaphoreSlim TemplateCloneLock = new(1, 1);
    private static SharedPostgresCluster? _sharedCluster;

    private int? _hostPort;
    private IContainer? _postgres;
    private string? _databaseName;
    private bool _usesSharedCluster;

    public FakeEmailSender Email { get; } = new();

    public bool IsolatedContainer { get; init; }
    public bool StablePortForRestart { get; init; }
    public string RuntimeConnectionString { get; private set; } = "";
    public string OwnerConnectionString { get; private set; } = "";
    public bool BrowserCookies { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public string? MigrationTarget { get; init; }
    public bool EnableResidueWorker { get; init; }
    public Action<IServiceCollection>? ConfigureTestServices { get; init; }

    private static (IContainer Container, int? HostPort) BuildPostgresContainer(int maxConnections, bool stablePort = false)
    {
        var hostNetwork = string.Equals(Environment.GetEnvironmentVariable("GRAINLEDGER_TEST_HOST_NETWORK"), "true", StringComparison.OrdinalIgnoreCase);
        var hostPort = hostNetwork ? ReserveHostPort() : (int?)null;

        if (hostPort is int port)
        {
            var container = new ContainerBuilder("postgres:17-alpine")
                .WithEnvironment("POSTGRES_DB", "grainledger_tests")
                .WithEnvironment("POSTGRES_USER", "postgres")
                .WithEnvironment("POSTGRES_PASSWORD", "postgres")
                .WithCommand("-c", "listen_addresses=127.0.0.1", "-p", port.ToString(), "-c", $"max_connections={maxConnections}")
                .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted(
                    "pg_isready", "-h", "127.0.0.1", "-p", port.ToString(), "-U", "postgres", "-d", "grainledger_tests"))
                .WithCreateParameterModifier(parameters => (parameters.HostConfig ?? throw new InvalidOperationException("Container host configuration unavailable")).NetworkMode = "host")
                .Build();
            return (container, hostPort);
        }

        // Docker can reassign a randomly published port on restart. Keep the same
        // loopback endpoint for the lifetime of a disposable recovery fixture.
        var pinned = stablePort ? ReserveHostPort() : (int?)null;
        var pg = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("grainledger_tests")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .WithCommand("-c", $"max_connections={maxConnections}");
        if (pinned is int mappedPort)
            pg = pg.WithPortBinding(mappedPort, 5432)
                .WithCreateParameterModifier(parameters =>
                {
                    var config = parameters.HostConfig ?? throw new InvalidOperationException("Container host configuration unavailable");
                    foreach (var binding in config.PortBindings["5432/tcp"])
                        binding.HostIP = "127.0.0.1";
                });
        return (pg.Build(), pinned);
    }

    private static string BuildOwnerConnectionString(IContainer container, int? hostPort, string database, int maxPoolSize = 15)
    {
        var baseConn = hostPort is int port
            ? new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = port,
                Database = database,
                Username = "postgres",
                Password = "postgres"
            }
            : new NpgsqlConnectionStringBuilder(((PostgreSqlContainer)container).GetConnectionString())
            {
                Database = database
            };
        baseConn.MaxPoolSize = maxPoolSize;
        return baseConn.ConnectionString;
    }

    private static async Task<SharedPostgresCluster> GetOrCreateSharedClusterAsync()
    {
        if (_sharedCluster is not null) return _sharedCluster;
        await SharedClusterInitLock.WaitAsync();
        try
        {
            if (_sharedCluster is not null) return _sharedCluster;
            var (container, hostPort) = BuildPostgresContainer(maxConnections: 300);
            await container.StartAsync();

            var adminConnStr = BuildOwnerConnectionString(container, hostPort, "grainledger_tests", maxPoolSize: 5);
            var templateConnStr = BuildOwnerConnectionString(container, hostPort, "grainledger_template", maxPoolSize: 5);
            await using (var admin = new NpgsqlConnection(adminConnStr))
            {
                await admin.OpenAsync();
                await using (var roleCmd = new NpgsqlCommand("CREATE ROLE grainledger_test_runtime LOGIN PASSWORD 'test-runtime' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT", admin))
                    await roleCmd.ExecuteNonQueryAsync();
                await using (var dbCmd = new NpgsqlCommand("CREATE DATABASE grainledger_template", admin))
                    await dbCmd.ExecuteNonQueryAsync();
            }

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(templateConnStr, npgsql => npgsql.MigrationsAssembly("GrainLedger.Api")
                    .MigrationsHistoryTable("__EFMigrationsHistory", "grainledger"))
                .Options;
            await using (var db = new AppDbContext(options))
                await db.Database.MigrateAsync();

            await LedgerDatabase.ConfigureRuntimeRoleAsync(templateConnStr, "grainledger_test_runtime");
            await using (var templateConn = new NpgsqlConnection(templateConnStr))
                NpgsqlConnection.ClearPool(templateConn);

            await using (var admin = new NpgsqlConnection(adminConnStr))
            {
                await admin.OpenAsync();
                await using var terminate = new NpgsqlCommand(
                    "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = 'grainledger_template' AND pid <> pg_backend_pid()", admin);
                await terminate.ExecuteNonQueryAsync();
            }

            var cluster = new SharedPostgresCluster(container, hostPort, adminConnStr);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { cluster.DisposeSync(); } catch { /* Testcontainers Ryuk also cleans up */ }
            };
            _sharedCluster = cluster;
            return cluster;
        }
        finally
        {
            SharedClusterInitLock.Release();
        }
    }

    private sealed class SharedPostgresCluster(IContainer container, int? hostPort, string adminConnectionString)
    {
        public string BuildConnectionString(string database, string? username = null, string? password = null)
        {
            var builder = new NpgsqlConnectionStringBuilder(BuildOwnerConnectionString(container, hostPort, database, maxPoolSize: 25));
            if (username is not null) builder.Username = username;
            if (password is not null) builder.Password = password;
            return builder.ConnectionString;
        }

        public async Task CloneTemplateDatabaseAsync(string databaseName)
        {
            await TemplateCloneLock.WaitAsync();
            try
            {
                await using var admin = new NpgsqlConnection(adminConnectionString);
                await admin.OpenAsync();
                await using var terminate = new NpgsqlCommand(
                    "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = 'grainledger_template' AND pid <> pg_backend_pid()", admin);
                await terminate.ExecuteNonQueryAsync();
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\" TEMPLATE grainledger_template", admin);
                await create.ExecuteNonQueryAsync();
            }
            finally
            {
                TemplateCloneLock.Release();
            }
        }

        public async Task CreateEmptyDatabaseAsync(string databaseName)
        {
            await using var admin = new NpgsqlConnection(adminConnectionString);
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin);
            await create.ExecuteNonQueryAsync();
        }

        public async Task DropDatabaseAsync(string databaseName)
        {
            try
            {
                await using var admin = new NpgsqlConnection(adminConnectionString);
                await admin.OpenAsync();
                await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", admin);
                await drop.ExecuteNonQueryAsync();
            }
            catch
            {
                // Best-effort cleanup; container is disposed at process exit.
            }
        }

        public void DisposeSync()
        {
            container.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (hostPort is int port)
            {
                lock (ReservedHostPorts)
                    ReservedHostPorts.Remove(port);
            }
        }
    }

    private static int ReserveHostPort()
    {
        while (true)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            lock (ReservedHostPorts)
            {
                if (ReservedHostPorts.Add(port))
                    return port;
            }
        }
    }
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:GrainLedger"] = RuntimeConnectionString,
            ["ConnectionStrings:GrainLedgerMigration"] = OwnerConnectionString,
            ["Ledger:RuntimeRole"] = "grainledger_test_runtime",
            ["ResiduePropagation:Enabled"] = EnableResidueWorker.ToString(),
            ["ResiduePropagation:PollSeconds"] = "1",
            ["ResiduePropagation:BatchSize"] = "2",
            ["Authentication:Google:ClientId"] = "tests-client",
            ["Authentication:Google:ClientSecret"] = "tests-secret",
            ["Authentication:Jwt:SigningKey"] = "tests-only-signing-key-at-least-thirty-two-bytes-long",
            ["Authentication:Jwt:Issuer"] = "GrainLedger",
            ["Authentication:Jwt:Audience"] = "GrainLedger.Api",
            ["Mail:Smtp:Host"] = "fake",
            ["Mail:FromAddress"] = "no-reply@example.com",
            ["FarmerInvitations:WebBaseUrl"] = "https://farmer.example.test",
            ["Bootstrap:AdminEmail"] = "admin@example.com"
        }));
        builder.ConfigureServices(services =>
        {
            services.PostConfigure<GoogleOptions>(GoogleDefaults.AuthenticationScheme, options =>
                options.Backchannel = new HttpClient(new FakeGoogleBackchannelHandler()));
            if (BrowserCookies)
            {
                // Test-only HTTP bridge. Production session validation and CSRF remain enabled.
                services.PostConfigure<CookieAuthenticationOptions>("GrainLedger.Application", options =>
                {
                    options.Cookie.Name = "GrainLedger.Session";
                    options.Cookie.SecurePolicy = Microsoft.AspNetCore.Http.CookieSecurePolicy.None;
                });
                services.PostConfigure<Microsoft.AspNetCore.Antiforgery.AntiforgeryOptions>(options =>
                {
                    options.Cookie.Name = "GrainLedger.Csrf";
                    options.Cookie.SecurePolicy = Microsoft.AspNetCore.Http.CookieSecurePolicy.None;
                });
            }
            services.RemoveAll<IEmailSender>(); services.AddSingleton<IEmailSender>(Email);
            services.RemoveAll<TimeProvider>(); services.AddSingleton(Clock);
            ConfigureTestServices?.Invoke(services);
        });
    }

    public async Task InitializeAsync()
    {
        if (IsolatedContainer)
        {
            (_postgres, _hostPort) = BuildPostgresContainer(maxConnections: 100, stablePort: StablePortForRestart);
            await _postgres.StartAsync();
            OwnerConnectionString = BuildOwnerConnectionString(_postgres, _hostPort, "grainledger_tests", maxPoolSize: 20);
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(OwnerConnectionString, npgsql => npgsql.MigrationsAssembly("GrainLedger.Api")
                    .MigrationsHistoryTable("__EFMigrationsHistory", "grainledger"))
                .Options;
            await using (var db = new AppDbContext(options))
            {
                if (MigrationTarget is null) await db.Database.MigrateAsync();
                else await Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db).MigrateAsync(MigrationTarget);
            }
            await using var owner = new NpgsqlConnection(OwnerConnectionString);
            await owner.OpenAsync();
            await using (var command = new NpgsqlCommand("CREATE ROLE grainledger_test_runtime LOGIN PASSWORD 'test-runtime' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT", owner))
                await command.ExecuteNonQueryAsync();
            await LedgerDatabase.ConfigureRuntimeRoleAsync(OwnerConnectionString, "grainledger_test_runtime");
            RuntimeConnectionString = new NpgsqlConnectionStringBuilder(OwnerConnectionString) { Username = "grainledger_test_runtime", Password = "test-runtime" }.ConnectionString;
        }
        else
        {
            _usesSharedCluster = true;
            var cluster = await GetOrCreateSharedClusterAsync();
            _databaseName = $"gl_t_{Guid.NewGuid():N}";
            OwnerConnectionString = cluster.BuildConnectionString(_databaseName);
            RuntimeConnectionString = cluster.BuildConnectionString(_databaseName, "grainledger_test_runtime", "test-runtime");
            if (MigrationTarget is null)
            {
                await cluster.CloneTemplateDatabaseAsync(_databaseName);
            }
            else
            {
                await cluster.CreateEmptyDatabaseAsync(_databaseName);
                var options = new DbContextOptionsBuilder<AppDbContext>()
                    .UseNpgsql(OwnerConnectionString, npgsql => npgsql.MigrationsAssembly("GrainLedger.Api")
                        .MigrationsHistoryTable("__EFMigrationsHistory", "grainledger"))
                    .Options;
                await using (var db = new AppDbContext(options))
                    await Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db).MigrateAsync(MigrationTarget);
                await LedgerDatabase.ConfigureRuntimeRoleAsync(OwnerConnectionString, "grainledger_test_runtime");
            }
        }
        _ = Services;
        await LedgerDatabase.ValidateRuntimeAsync(RuntimeConnectionString);
    }

    public new async Task DisposeAsync()
    {
        try
        {
            await base.DisposeAsync();
        }
        finally
        {
            if (_usesSharedCluster)
            {
                if (!string.IsNullOrEmpty(OwnerConnectionString))
                {
                    await using var owner = new NpgsqlConnection(OwnerConnectionString);
                    NpgsqlConnection.ClearPool(owner);
                }
                if (!string.IsNullOrEmpty(RuntimeConnectionString))
                {
                    await using var runtime = new NpgsqlConnection(RuntimeConnectionString);
                    NpgsqlConnection.ClearPool(runtime);
                }
                if (_sharedCluster is not null && _databaseName is not null)
                    await _sharedCluster.DropDatabaseAsync(_databaseName);
            }
            else
            {
                try
                {
                    if (_postgres is not null)
                        await _postgres.DisposeAsync();
                }
                finally
                {
                    if (_hostPort is int port)
                    {
                        lock (ReservedHostPorts)
                            ReservedHostPorts.Remove(port);
                    }
                }
            }
        }
    }

    public async Task<(User User, LoginSession Session)> SeedUserAsync(string? role, Guid? organizationId = null, bool active = true)
    {
        using var scope = Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = new User { Provider = "google", ProviderSubject = Guid.NewGuid().ToString(), Email = $"{Guid.NewGuid():N}@example.com", DisplayName = "Test User", Role = role, OrganizationId = organizationId, IsActive = active };
        var session = new LoginSession { User = user, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
        db.AddRange(user, session); await db.SaveChangesAsync(); return (user, session);
    }

    public async Task<LoginSession> SeedSessionAsync(User user)
    {
        using var scope = Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = new LoginSession { UserId = user.Id, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15) };
        db.Sessions.Add(session); await db.SaveChangesAsync(); return session;
    }

    public async Task<Organization> SeedOrganizationAsync(OrganizationKind kind, string? name = null)
    {
        using var scope = Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (kind == OrganizationKind.Mill)
        {
            var existing = await db.Organizations.AsNoTracking().SingleOrDefaultAsync(x => x.Kind == OrganizationKind.Mill);
            if (existing is not null) return existing;
        }
        var organization = new Organization { Name = name ?? $"{kind}-{Guid.NewGuid():N}", Kind = kind };
        db.Organizations.Add(organization); await db.SaveChangesAsync(); return organization;
    }

    public HttpClient CreateRealCookieClient(User user, LoginSession session)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true });
        var cookie = ProtectSessionCookie(user, session);
        client.DefaultRequestHeaders.Add("Cookie", $"{cookie.Name}={cookie.Value}");
        return client;
    }

    public (string Name, string Value) ProtectSessionCookie(User user, LoginSession session)
    {
        using var scope = Services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("GrainLedger.Application");
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim("session_id", session.Id.ToString())], "GrainLedger.Application");
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), new AuthenticationProperties { ExpiresUtc = session.ExpiresAt }, "GrainLedger.Application");
        return (options.Cookie.Name!, options.TicketDataFormat.Protect(ticket));
    }
}

public sealed class FakeEmailSender : IEmailSender
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _verification = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _reset = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _invitations = new(StringComparer.OrdinalIgnoreCase);
    public bool IsConfigured => true;
    public bool FailDelivery { get; set; }
    public Task SendVerificationCodeAsync(string email, string displayName, string code, CancellationToken cancellationToken)
    { if (FailDelivery) throw new EmailDeliveryException(); _verification[email] = code; return Task.CompletedTask; }
    public Task SendPasswordResetCodeAsync(string email, string displayName, string code, CancellationToken cancellationToken)
    { if (FailDelivery) throw new EmailDeliveryException(); _reset[email] = code; return Task.CompletedTask; }
    public Task SendFarmerInvitationAsync(string email, string displayName, string invitationUrl, CancellationToken cancellationToken)
    { if (FailDelivery) throw new EmailDeliveryException(); _invitations[email] = invitationUrl; return Task.CompletedTask; }
    public string VerificationCode(string email) => _verification[email];
    public string ResetCode(string email) => _reset[email];
    public string InvitationUrl(string email) => _invitations[email];
}

internal sealed class FakeGoogleBackchannelHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.AbsoluteUri.Contains("/token", StringComparison.Ordinal) == true)
        {
            var form = await request.Content!.ReadAsStringAsync(cancellationToken);
            var code = Uri.UnescapeDataString(form.Split('&').Select(x => x.Split('=', 2)).Single(x => x[0] == "code")[1].Replace('+', ' '));
            return Json(new { access_token = code, token_type = "Bearer", expires_in = 3600 });
        }

        if (request.RequestUri?.AbsoluteUri.Contains("userinfo", StringComparison.Ordinal) == true)
        {
            var token = request.Headers.Authorization?.Parameter ?? "missing";
            // Match GoogleDefaults.UserInformationEndpoint (/oauth2/v3/userinfo): sub and email_verified.
            if (token.StartsWith("missing-verification-", StringComparison.Ordinal))
                return Json(new { sub = $"subject-{token}", email = $"{token}@example.com", name = "OAuth Test User" });
            var verified = !token.StartsWith("unverified-", StringComparison.Ordinal);
            return Json(new { sub = $"subject-{token}", email = $"{token}@example.com", email_verified = verified, name = "OAuth Test User" });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
