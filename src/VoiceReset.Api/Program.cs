using System.Threading.RateLimiting;
using VoiceReset.Api.Ops;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services;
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
if (mocks.Enabled)
{
    builder.Services.AddSingleton<MockEnterprise>();
    builder.Services.AddSingleton<IIdentityIssuer>(services => services.GetRequiredService<MockEnterprise>());
    builder.Services.AddSingleton<IResetService>(services => services.GetRequiredService<MockEnterprise>());
    builder.Services.AddSingleton<MockTicketService>();
    builder.Services.AddSingleton<ITicketService>(services => services.GetRequiredService<MockTicketService>());
}
else
{
    // The interviewer's mock contract has not been supplied. Its HTTP adapters register here.
    throw new InvalidOperationException(
        "No adapters for the interviewer's mock services exist yet. Set Mocks:Enabled=true to run with the in-process stand-ins.");
}

// The dev routes hand out the stand-in inbox, so outside Development they exist only behind a key.
if (mocks is { Enabled: true, DevEndpoints: true }
    && !builder.Environment.IsDevelopment()
    && (mocks.DevKey?.Trim().Length ?? 0) < DevAccess.MinKeyLength)
{
    throw new InvalidOperationException(
        $"Mocks:DevEndpoints outside Development needs Mocks:DevKey, at least {DevAccess.MinKeyLength} characters long.");
}

builder.Services.AddSingleton<DevAccess>();

var voice = builder.Services.AddVoice(builder.Configuration);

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

app.MapGet("/healthz", () => new
{
    status = "ok",
    commit = BuildInfo.Commit,
    telephony = voice.TelephonyConfigured,
    standInServices = mocks.Enabled,
});

app.MapResetForm();

if (voice.TelephonyConfigured)
{
    app.MapVoice();
}

if (mocks is { Enabled: true, DevEndpoints: true })
{
    app.MapDevEndpoints();
    app.MapDemoConsole();
}

app.Run();

public partial class Program;
