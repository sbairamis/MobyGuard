using System.Security.Claims;
using Asp.Versioning;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MobyGuard.Auth;
using MobyGuard.Commands;
using MobyGuard.Configuration;
using MobyGuard.Database.Context;
using MobyGuard.Extensions;
using MobyGuard.Global;
using MobyGuard.HealthChecks;
using MobyGuard.Helpers;
using MobyGuard.Middleware;
using MobyGuard.Repos;
using MobyGuard.Seeders;
using MobyGuard.Services;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
                       ?? throw new InvalidOperationException("Connection string 'DefaultConnection' could not be found.");

builder.Services.AddValidatedOptions<RegistryTokenOptions>();
builder.Services.AddValidatedOptions<PasswordOptions>();
builder.Services.AddValidatedOptions<AuditLogOptions>();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
                             | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;

    // MobyGuard runs behind a reverse proxy that reaches it over loopback or a private network, such as a Docker
    // network. Forwarded headers are accepted from those addresses only, so a client that reaches MobyGuard
    // directly from a public address cannot choose the IP or scheme MobyGuard records for it.
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();
    foreach (var network in ForwardedHeadersSetup.TrustedProxyNetworks)
    {
        options.KnownIPNetworks.Add(network);
    }
});

// Runs after ASP.NET Core has read AllowedHosts into the options.
builder.Services.PostConfigure<HostFilteringOptions>(options =>
    options.AllowedHosts = HostFilteringSetup.WithInternalHosts(options.AllowedHosts));

builder.Services.AddControllers();

builder.Services.AddApiVersioning(options =>
{
    options.DefaultApiVersion = new ApiVersion(1, 0);
    options.AssumeDefaultVersionWhenUnspecified = true;
    options.ReportApiVersions = true;
    options.ApiVersionReader = new UrlSegmentApiVersionReader();
})
.AddMvc()
.AddApiExplorer(options =>
{
    options.GroupNameFormat = "'v'VVV";
    options.SubstituteApiVersionInUrl = true;
})
.AddOpenApi();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<RegistryTokenSigner>();

builder.Services.AddHttpClient("DockerRegistry", client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.MaxResponseContentBufferSize = RegistryProtocol.MaxResponseBytes;
});

builder.Services.AddHttpClient("OutboundWebhook", client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    ConnectCallback = WebhookUrlValidator.ConnectWithSsrfCheckAsync
});

builder.Services.AddScoped<AuditService>();
builder.Services.AddScoped<AuditLogRepository>();
builder.Services.AddScoped<OutboundWebhookDispatcher>();
builder.Services.AddSingleton<OutboundWebhookQueue>();
builder.Services.AddHostedService<OutboundWebhookWorker>();
builder.Services.AddScoped<RegistryRepository>();
builder.Services.AddScoped<RepositoryPermissionRepository>();
builder.Services.AddScoped<RetentionPolicyRepository>();
builder.Services.AddSingleton<RetentionRunGate>();
builder.Services.AddSingleton<RetentionRunTracker>();
builder.Services.AddSingleton<RetentionPolicySchedulerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetentionPolicySchedulerService>());
builder.Services.AddScoped<TokenRepository>();
builder.Services.AddScoped<RegistryEventRepository>();
builder.Services.AddScoped<UserRepository>();
builder.Services.AddScoped<UserTypeRepository>();
builder.Services.AddScoped<WebhookSubscriptionRepository>();

builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("Database")
    .AddCheck<RegistryKeyHealthCheck>("RegistrySigningKey");

builder.Services.AddMemoryCache();
builder.Services.AddSingleton<SessionCacheService>();
builder.Services.AddSingleton<SetupTokenService>();
builder.Services.AddScoped<SessionService>();
builder.Services.AddSingleton<PasswordHasher>();
builder.Services.AddSingleton<PasswordCheckLimiter>();
builder.Services.AddSingleton<SignInLockout>();
builder.Services.AddScoped<KnownClientService>();
builder.Services.AddScoped<CredentialVerifier>();
builder.Services.AddScoped<ResetAdminPasswordCommand>();
builder.Services.AddSingleton<RegistryEventAuthenticator>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "mobyguard_session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.Cookie.Path = "/";
        options.ExpireTimeSpan = TimeSpan.FromDays(Variables.SessionExpiryDays);
        options.SlidingExpiration = true;

        options.Events = new CookieAuthenticationEvents
        {
            OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            },
            OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            },
            OnValidatePrincipal = context =>
            {
                var subClaim = context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                var jtiClaim = context.Principal?.FindFirst("jti")?.Value;

                if (!int.TryParse(subClaim, out var userId) || string.IsNullOrWhiteSpace(jtiClaim))
                {
                    context.RejectPrincipal();
                    return Task.CompletedTask;
                }

                var sessionCache = context.HttpContext.RequestServices.GetRequiredService<SessionCacheService>();

                if (!sessionCache.IsAccessTokenActive(userId, jtiClaim))
                {
                    context.RejectPrincipal();
                }

                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

builder.Services.AddHttpContextAccessor();

builder.Services.AddDbContext<DatabaseContext>(options => options.UseSqlite(connectionString));

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<UnexpectedErrorHandler>();

var app = builder.Build();

app.Services.GetRequiredService<IStartupValidator>().Validate();

var registryTokenOptions = app.Services.GetRequiredService<IOptions<RegistryTokenOptions>>().Value;
if (SigningKeyFiles.EnsureExist(registryTokenOptions, app.Services.GetRequiredService<TimeProvider>()))
{
    app.Logger.LogInformation(
        "Created a token signing key at {KeyPath} and its certificate at {CertificatePath}. The registry must trust that certificate.",
        registryTokenOptions.PrivateKeyPath, registryTokenOptions.CertificatePath);
}

app.Services.GetRequiredService<RegistryTokenSigner>();

app.UseForwardedHeaders();

app.UseUntrustedProxyWarning();

app.UseSecurityHeaders();

app.UseExceptionHandler();

app.UseStatusCodePages();

app.MapHealthChecks("/api/v1/health");

using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;

    var dbContext = services.GetRequiredService<DatabaseContext>();

    var dataSource = new SqliteConnectionStringBuilder(dbContext.Database.GetConnectionString()).DataSource;
    if (Path.GetDirectoryName(Path.GetFullPath(dataSource)) is { Length: > 0 } directory)
    {
        Directory.CreateDirectory(directory);
    }

    dbContext.Database.Migrate();

    dbContext.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");

    DbInitializer.Initialize(dbContext);

    PasswordHashInitializer.Initialize(dbContext, services.GetRequiredService<PasswordHasher>(), app.Logger);

    if (args is [ResetAdminPasswordCommand.Name])
    {
        return services.GetRequiredService<ResetAdminPasswordCommand>().Run(Console.Out);
    }

    if (!dbContext.Users.Any())
    {
        services.GetRequiredService<SetupTokenService>().EnsureTokenGenerated();
    }
}

if (string.IsNullOrWhiteSpace(registryTokenOptions.WebhookSecret))
{
    app.Logger.LogWarning(
        "RegistryTokenOptions:WebhookSecret is not configured. The /api/v1/Registry/events endpoint is disabled until a secret is set.");
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().WithDocumentPerVersion();
}

app.UseDefaultFiles();

app.UseStaticFiles();

app.UseAuthentication();

app.UseCsrfProtection();

app.UseAuthorization();

app.MapControllers();

app.MapFallbackToFile("index.html");

// Listens where ASP.NET Core does by default: port 8080 in the container (ASPNETCORE_HTTP_PORTS, set by the
// .NET base image). ASPNETCORE_URLS or ASPNETCORE_HTTP_PORTS change it.
app.Run();

return 0;
