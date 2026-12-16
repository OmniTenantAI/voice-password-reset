using System.Threading.RateLimiting;
using VoiceReset.Api.Ops;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services.Http;
using VoiceReset.Api.Services.Mock;
using VoiceReset.Api.Voice;
using VoiceReset.Api.Web;

var builder = WebApplication.CreateBuilder(args);

// The reset link's token arrives in a URL. The host's per-request log line prints the full URL,
// so it stays off whatever the configured log level is.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

builder.Services.Configure<RecoveryOptions>(builder.Configuration.GetSection(RecoveryOptions.Section));
builder.Services.Configure<StoreOptions>(builder.Configuration.GetSection(StoreOptions.Section));
builder.Services.Configure<MockOptions>(builder.Configuration.GetSection(MockOptions.Section));
builder.Services.Configure<VoiceOptions>(builder.Configuration.GetSection(VoiceOptions.Section));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ISessionStore, SqliteSessionStore>();
builder.Services.AddSingleton<RecoveryOrchestrator>();
builder.Services.AddSingleton<ToolDispatcher>();
builder.Services.AddSingleton<Reconciler>();
builder.Services.AddHostedService(services => services.GetRequiredService<Reconciler>());

var mocks = builder.Configuration.GetSection(MockOptions.Section).Get<MockOptions>() ?? new MockOptions();

// Each enterprise service is its HTTP adapter when Enterprise:<service>:BaseUrl is set, and its
// in-process stand-in otherwise.
var enterprise = builder.Services.AddEnterprise(builder.Configuration, mocks);

// The dev routes and demo pages show the stand-in inbox and tickets, so they exist only while
// every service is a stand-in. With a real issuer this process holds no inbox to show.
var devRoutes = mocks.DevEndpoints && enterprise is { StandInRecovery: true, StandInTickets: true };

// Outside Development they exist only behind a key.
if (devRoutes
    && !builder.Environment.IsDevelopment()
    && (mocks.DevKey?.Trim().Length ?? 0) < DevAccess.MinKeyLength)
{
    throw new InvalidOperationException(
        $"Mocks:DevEndpoints outside Development needs Mocks:DevKey, at least {DevAccess.MinKeyLength} characters long.");
}

builder.Services.AddSingleton<DevAccess>();
if (devRoutes)
{
    builder.Services.AddSingleton<ToolTrace>();
}

var voice = builder.Services.AddVoice(builder.Configuration);

// A call's redacted transcript is read through the dev routes, so it is kept only where they are.
if (devRoutes && voice.Transcript)
{
    var folder = string.IsNullOrWhiteSpace(voice.TranscriptFolder) ? null : Path.GetFullPath(voice.TranscriptFolder, builder.Environment.ContentRootPath);
    builder.Services.AddSingleton(services => new CallTranscript(
        services.GetRequiredService<TimeProvider>(), folder, services.GetRequiredService<ILogger<CallTranscript>>()));
}

builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.AddPolicy(ResetFormEndpoints.RateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
app.UseRateLimiter();

app.MapMethods("/healthz", ["GET", "HEAD"], () => new
{
    status = "ok",
    commit = BuildInfo.Commit,
    telephony = voice.TelephonyConfigured,
    standInServices = enterprise.StandInRecovery || enterprise.StandInTickets,
    services = new
    {
        recovery = enterprise.StandInRecovery ? "stand-in" : "http",
        tickets = enterprise.StandInTickets ? "stand-in" : "http",
    },
});

app.MapResetForm();

if (voice.TelephonyConfigured)
{
    app.MapVoice();
}

if (devRoutes)
{
    app.MapDevEndpoints();
    app.MapDemoConsole();
}

app.Run();

public partial class Program;
