using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MobyGuard.Auth;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Global;
using MobyGuard.Helpers;
using MobyGuard.Seeders;
using MobyGuard.Services;
using Respawn;

namespace MobyGuard.Tests;

public class CustomWebApplicationFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string WebhookSecret = "test-registry-webhook-secret";

    /// <summary>
    /// Test-only request header that sets the connection's client address, so tests can act as different clients.
    /// MobyGuard itself only uses the address of the connection.
    /// </summary>
    public const string TestClientAddressHeader = "X-Test-Client-Address";

    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "mobyguard-tests", Guid.NewGuid().ToString("N"));
    private string _dbPath = string.Empty;
    private string _certPath = string.Empty;
    private string _keyPath = string.Empty;
    private DbConnection _dbConnection = default!;
    private Respawner _respawner = default!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_tempDirectory);
        _dbPath = Path.Combine(_tempDirectory, "mobyguard-test.db");
        GenerateSelfSignedCert();

        // Start the app so Program.cs creates and migrates the SQLite database.
        _ = Server;

        _dbConnection = new SqliteConnection($"Data Source={_dbPath}");
        await _dbConnection.OpenAsync();

        _respawner = await Respawner.CreateAsync(_dbConnection, new RespawnerOptions
        {
            DbAdapter = DbAdapter.Sqlite,
            WithReseed = true,
            TablesToIgnore = [new Respawn.Graph.Table("__EFMigrationsHistory")]
        });
    }

    private void GenerateSelfSignedCert()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=mobyguard-token-issuer", ecdsa, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));

        _certPath = Path.Combine(_tempDirectory, "registry-auth.crt");
        _keyPath = Path.Combine(_tempDirectory, "registry-auth.key");

        File.WriteAllText(_certPath, cert.ExportCertificatePem());
        File.WriteAllText(_keyPath, ecdsa.ExportPkcs8PrivateKeyPem());
    }

    public TestClock Clock { get; } = new();
    public FakeDockerRegistryHandler RegistryHandler { get; } = new();
    public FakeOutboundWebhookHandler OutboundWebhookHandler { get; } = new();

    /// <summary>Waits for notifications queued by earlier requests to reach <see cref="OutboundWebhookHandler"/>.</summary>
    public Task WaitForOutboundWebhooksAsync()
        => Services.GetRequiredService<OutboundWebhookQueue>().WaitUntilIdleAsync(TimeSpan.FromSeconds(30));

    /// <summary>Fails database queries on demand; see <see cref="DatabaseFaultInterceptor"/>.</summary>
    public DatabaseFaultInterceptor DatabaseFaults { get; } = new();

    public async Task ResetDatabaseAsync()
    {
        DatabaseFaults.Clear();
        Clock.Reset();

        // Let the previous test's notifications finish, so they neither land in this test nor write to a reset database.
        await WaitForOutboundWebhooksAsync();
        RegistryHandler.Reset();
        OutboundWebhookHandler.Reset();

        await _respawner.ResetAsync(_dbConnection);

        using var scope = Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<SessionCacheService>().ClearAll();
        scope.ServiceProvider.GetRequiredService<RetentionPolicySchedulerService>().ResetAuditPurgeSchedule();
        (scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>() as Microsoft.Extensions.Caching.Memory.MemoryCache)?.Compact(1.0);

        var dbContext = scope.ServiceProvider.GetRequiredService<DatabaseContext>();

        DbInitializer.Initialize(dbContext);

        SeedTestUsers(dbContext, scope.ServiceProvider.GetRequiredService<PasswordHasher>());
    }

    private static void SeedTestUsers(DatabaseContext context, PasswordHasher passwordHasher)
    {
        foreach (var userType in Enum.GetValues<PrimaryKeys.UserTypes>())
        {
            var name = userType.ToString();

            context.Users.Add(new User
            {
                Id = (int)userType,
                Username = name,
                Password = passwordHasher.Hash(name.ToLowerInvariant()),
                IsActive = true,
                UserTypeId = (int)userType,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }

        context.SaveChanges();
        context.ResetIdentitySequence<User>();
    }

    public async Task<HttpClient> CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes userType)
    {
        var client = CreateClient();

        var username = userType.ToString();

        if (userType == PrimaryKeys.UserTypes.Service)
        {
            using var scope = Services.CreateScope();
            var sessionCache = scope.ServiceProvider.GetRequiredService<SessionCacheService>();
            var cookieOptions = scope.ServiceProvider
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(CookieAuthenticationDefaults.AuthenticationScheme);

            var jti = Guid.NewGuid().ToString("N");
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, ((int)userType).ToString()),
                new Claim(ClaimTypes.Name, username),
                new Claim(ClaimTypes.Role, Roles.Service),
                new Claim("jti", jti)
            };
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            var principal = new ClaimsPrincipal(identity);
            var props = new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = DateTimeOffset.UtcNow.AddDays(Variables.SessionExpiryDays)
            };
            var ticket = new AuthenticationTicket(principal, props, CookieAuthenticationDefaults.AuthenticationScheme);
            var cookieValue = cookieOptions.TicketDataFormat.Protect(ticket);

            sessionCache.StoreActiveAccessToken((int)userType, jti, TimeSpan.FromDays(Variables.SessionExpiryDays));
            client.DefaultRequestHeaders.Add("Cookie", $"{cookieOptions.Cookie.Name}={cookieValue}");
            return client;
        }

        var response = await client.PostAsJsonAsync(
            "/api/v1/User/login",
            new LoginUserDto { Username = username, Password = username.ToLowerInvariant() },
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();

        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}");
        builder.UseSetting("RegistryTokenOptions:CertificatePath", _certPath);
        builder.UseSetting("RegistryTokenOptions:PrivateKeyPath", _keyPath);

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IStartupFilter>(new TestClientAddressStartupFilter());

            services.RemoveAll(typeof(DbContextOptions<DatabaseContext>));
            services.RemoveAll(typeof(DatabaseContext));

            services.AddDbContext<DatabaseContext>(options =>
            {
                options.UseSqlite($"Data Source={_dbPath}");
                options.AddInterceptors(DatabaseFaults);
            });

            services.AddHttpClient("DockerRegistry")
                .ConfigurePrimaryHttpMessageHandler(() => RegistryHandler);

            services.AddHttpClient("OutboundWebhook")
                .ConfigurePrimaryHttpMessageHandler(() => OutboundWebhookHandler);
        });

        // The test server cannot limit the size of a request body, and ASP.NET Core warns about that twice on every
        // request to an endpoint with [RequestSizeLimit]: more than half of the test output. The limits are tested on
        // Kestrel, by UserControllerTests.AnonymousEndpoints_RefuseAnOversizedBody.
        builder.ConfigureLogging(logging => logging
            .AddFilter("Microsoft.AspNetCore.Routing.EndpointRoutingMiddleware", LogLevel.Error)
            .AddFilter("Microsoft.AspNetCore.Mvc.Filters.RequestSizeLimitFilter", LogLevel.Error));
    }

    private sealed class TestClientAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[TestClientAddressHeader].ToString(), out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }

                return nextMiddleware(context);
            });
            next(app);
        };
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();

        if (_dbConnection is not null)
        {
            await _dbConnection.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();

        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }
}
