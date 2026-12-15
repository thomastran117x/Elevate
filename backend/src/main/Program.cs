using backend.main.application.bootstrap;
using backend.main.application.environment;
using backend.main.application.features;
using backend.main.application.handlers;
using backend.main.application.openapi;
using backend.main.application.security;
using backend.main.application.security.authorization;
using backend.main.application.telemetry;
using backend.main.features.auth.events;
using backend.main.features.cache;
using backend.main.features.clubs.realtime;
using backend.main.infrastructure.database.core;
using backend.main.infrastructure.redis;
using backend.main.seeders;
using backend.main.shared.utilities.logger;

using Microsoft.AspNetCore.SignalR;

using Serilog;

ContainerExitOnUnhandledException.Register();

Logger.Configure(o =>
{
    o.EnableFileLogging = true;
    o.MinFileLevel = backend.main.shared.utilities.logger.LogLevel.Warn;
    o.LogDirectory = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "logs")
    );
});

var isOpenApiDocumentMode = OpenApiDocumentMode.ShouldSkipStartupSideEffects;
if (!isOpenApiDocumentMode)
{
    // Before the builder reads configuration, so a local .env reaches IConfiguration too.
    EnvironmentSetting.Load();
}

var builder = WebApplication.CreateBuilder(args);
var isTesting = builder.Environment.IsEnvironment("Testing");
var suppressStartupSideEffects = isTesting || isOpenApiDocumentMode;
builder.Services.AddSingleton(Logger.GetOptions());
builder.Services.AddFeatureFlags();

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 1_048_576; // 1 MB
});

var port = builder.ConfigureServerUrls();

if (!isOpenApiDocumentMode)
{
    EnvironmentSetting.Validate();
}

builder.Host.UseMinimalSerilog();

builder.Services
    .AddControllersWithViews(options =>
    {
        options.Conventions.Insert(0, new RoutePrefixConvention(RoutePaths.ApiPrefix));
        options.Filters.Add<ResourcePermissionActionFilter>();
    })
    .AddJsonOptions(options => RequestTextJsonMetadata.Configure(options.JsonSerializerOptions));
builder.Services.AddApiResponseConventions();
builder.Services.AddAppOpenApi();
builder.Services.AddSignalR(options =>
{
    options.AddFilter<ClubRealtimeExceptionFilter>();
    options.AddFilter<ResourcePermissionHubFilter>();
});
builder.Services.AddSingleton<ClubRealtimeExceptionFilter>();

builder.Services.AddApplicationServices(
    builder.Configuration,
    includeHostedServices: !suppressStartupSideEffects
);
builder.Services.AddHttpContextAccessor();
builder.Services.AddClientRequestInspection();
// Off unless OTEL_EXPORTER_OTLP_ENDPOINT is set; see docs/operations/monitoring.md.
builder.Services.AddMetricsExport(builder.Configuration, "eventxperience-api", AuthSecurityMetrics.MeterName);

builder.Services.AddAppDatabase(
    builder.Configuration,
    useInMemorySqlite: isOpenApiDocumentMode
);
if (suppressStartupSideEffects)
{
    builder.Services.AddSingleton(new RedisHealth());
    builder.Services.AddSingleton<ICacheService, NoOpCacheService>();
}
else
{
    builder.Services.AddAppRedis(builder.Configuration);
}

builder.Services.AddJwtAuth(builder.Configuration);
builder.Services.AddCustomCors(builder.Configuration);
builder.Services.AddCustomCsrf();
// The OpenAPI export has no Redis and issues no tokens; everything else shares the Redis key ring.
builder.Services.AddAppDataProtection(persistKeysToRedis: !isOpenApiDocumentMode);
builder.Services.AddInMemoryRateLimiter(builder.Configuration);
builder.Services.AddCustomRequestTimeouts();
builder.Services.AddForwardedHeaders(builder.Configuration);

builder.Services.AddWebConfiguration(builder.Configuration);

var app = builder.Build();

Logger.SetInstance(app.Services.GetRequiredService<ICustomLogger>());

if (!suppressStartupSideEffects)
{
    await DatabaseConfig.VerifyDatabaseConnectionAsync(app.Services);
    await DatabaseConfig.EnsureDatabaseMigratedAsync(app.Services);
    await app.Services.SeedAppDataAsync();
}

app.UseForwardedHeaders();

app.UseMiddleware<GlobalExceptionHandler>();

app.UseRequestId();

app.UseAuthorizationDenialObserver();

app.UseRouting();

// After routing, so the endpoint is known, and before the rate limiter and authentication, so their
// short-circuited responses are timed with everything else.
app.UseAuthOperationMetrics();

app.UseRequestTimeouts();

app.UseSecurityHeaders();
app.UseHttpsEnforcement();

app.UseCors(CorsConfiguration.DefaultPolicyName);

app.UseSerilogRequestLogging(opts =>
{
    opts.MessageTemplate =
        "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";

    opts.EnrichDiagnosticContext = (ctx, http) =>
    {
        ctx.Set("RequestHost", http.Request.Host.Value!);
        ctx.Set("RequestScheme", http.Request.Scheme);
        ctx.Set("UserAgent", http.Request.Headers.UserAgent.ToString());
    };
});

app.UseRefreshCsrfValidation();

app.UseAuthentication();
app.UseAuthorization();

// The limiter was configured but never mounted, so every [EnableRateLimiting] attribute and the
// global partition were inert. It is mounted here because the anonymous username availability
// endpoint is an enumeration surface that depends on its policy actually running.
//
// Placed after authentication on purpose: the global partition key prefers the authenticated
// user id and only falls back to the client address. Mounted any earlier, HttpContext.User is
// still anonymous, so every signed-in request would share one per-IP bucket and users behind a
// common NAT or proxy would throttle each other.
//
// Skipped under Testing: the integration suite drives hundreds of auth requests from a single
// client address, which no realistic policy would allow. The RateLimiter:* overrides in
// TestWebApplicationFactory cannot raise the limits either, because AddInMemoryRateLimiter reads
// configuration when services are registered — before WebApplicationFactory layers its own
// sources in — which is the same reason the factory re-registers AppDatabaseContext by hand
// rather than relying on Database:ConnectionString.
if (!isTesting || builder.Configuration.GetValue<bool>("Testing:EnableRateLimiter"))
{
    app.UseRateLimiter();
}

app.UseClientRequestInspection();

app.MapAppOpenApi();

app.MapControllers();

// Hub connections are long-lived by design: a WebSocket stays open, and the long-polling
// fallback holds a request for ~90s. The global 30s default request timeout would abort all
// of them on a loop, so the hub opts out exactly as the SSE endpoints it replaced did.
app.MapHub<ClubRealtimeHub>(RoutePaths.ClubRealtimeHubPath).DisableRequestTimeout();

app.UseJsonNotFound();

var redisHealth = app.Services.GetRequiredService<RedisHealth>();

Logger.Info($"Server is listening on port {port}");

app.Run();

public partial class Program;
