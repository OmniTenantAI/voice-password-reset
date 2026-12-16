using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using VoiceReset.Api.Services.Mock;
using VoiceReset.Api.Voice;

namespace VoiceReset.Api.Web;

/// <summary>
/// The demo pages: the console, which stands in for the phone call by pressing the voice agent's
/// tools over the /dev routes, and the inbox, which a caller on a real call reads their code and
/// link from. Mapped only where the /dev routes are, so they are absent wherever those are.
///
/// Contract:
/// - With a dev key configured, every page and script here redirects to the unlock page until
///   the browser holds the cookie it sets. The stylesheet and the unlock page itself are open.
/// - Mocks:OpenInbox lifts the key from the inbox only: its page, its script, the account list
///   and each stand-in mailbox. The console and every /dev route keep the key.
/// - The inbox's data routes only read, and answer 401 where the page would redirect.
/// - No page here handles a password: the reset form opens in a tab of its own.
/// - The transcript pages show only what <see cref="CallTranscript"/> kept, behind the key unless
///   Mocks:OpenTranscripts lifts it from them alone, and are absent where no transcript is kept.
///   They never name a session. Without the key a call is shown only once it has ended, because a
///   line can be withheld after it was first kept.
/// </summary>
public static class DemoConsoleEndpoints
{
    private const string UnlockPath = "/demo/unlock";
    private const int MaxUnlockBodyBytes = 2048;

    private const string PagePolicy =
        "default-src 'none'; style-src 'self'; script-src 'self'; connect-src 'self'; img-src data:; "
        + "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private const string UnlockPolicy =
        "default-src 'none'; style-src 'self'; img-src data:; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    public static void MapDemoConsole(this WebApplication app)
    {
        app.MapGet("/", () => Results.Redirect("/demo"));
        app.MapGet("/demo/console.css", (HttpContext context) => Asset(context, "console.css", "text/css; charset=utf-8", PagePolicy));

        var locked = app.MapGroup("/demo").AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<DevAccess>().Allows(context.HttpContext.Request)
                ? await next(context)
                : Results.Redirect(UnlockPath));
        locked.MapGet("", (HttpContext context) => Asset(context, "console.html", "text/html; charset=utf-8", PagePolicy));
        locked.MapGet("/console.js", (HttpContext context) => Asset(context, "console.js", "text/javascript; charset=utf-8", PagePolicy));

        var transcripts = app.MapGroup("/demo/transcripts").AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<IOptions<MockOptions>>().Value.OpenTranscripts || HasKey(context.HttpContext)
                ? await next(context)
                : Results.Redirect(UnlockPath));
        transcripts.MapGet("", (HttpContext context) => TranscriptList(context));
        transcripts.MapGet("/{reference}", (string reference, string? format, HttpContext context) => Transcript(context, reference, format));

        var inboxPages = app.MapGroup("/demo").AddEndpointFilter(async (context, next) =>
            InboxAllowed(context.HttpContext) ? await next(context) : Results.Redirect(UnlockPath));
        inboxPages.MapGet("/inbox", (HttpContext context) => Asset(context, "inbox.html", "text/html; charset=utf-8", PagePolicy));
        inboxPages.MapGet("/inbox.js", (HttpContext context) => Asset(context, "inbox.js", "text/javascript; charset=utf-8", PagePolicy));

        var inboxData = app.MapGroup("/demo/inbox").AddEndpointFilter(async (context, next) =>
        {
            if (!InboxAllowed(context.HttpContext))
            {
                return Results.Unauthorized();
            }

            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        inboxData.MapGet("/accounts", (MockEnterprise enterprise) =>
            enterprise.Accounts.Select(account => new { account.Identifier, account.Locked }));
        inboxData.MapGet("/{account}/messages", (string account, MockEnterprise enterprise) => enterprise.ReadInbox(account));

        app.MapGet(UnlockPath, (HttpContext context, DevAccess access) =>
            access.Allows(context.Request)
                ? Results.Redirect("/demo")
                : UnlockPage(context, refused: context.Request.Query.ContainsKey("refused")));

        app.MapPost(UnlockPath, async (HttpContext context, DevAccess access, CancellationToken ct) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = MaxUnlockBodyBytes;
            }

            if (!context.Request.HasFormContentType)
            {
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            }

            IFormCollection form;
            try
            {
                form = await context.Request.ReadFormAsync(ct);
            }
            catch (InvalidDataException)
            {
                return Results.BadRequest();
            }
            catch (BadHttpRequestException ex)
            {
                // A body over the limit, or one that stops part way: refused here, so it is not logged as a fault.
                return Results.StatusCode(ex.StatusCode);
            }

            if (!access.KeyMatches(form["key"].ToString()))
            {
                return Results.Redirect(UnlockPath + "?refused");
            }

            access.Grant(context);
            return Results.Redirect("/demo");
        }).RequireRateLimiting(ResetFormEndpoints.RateLimitPolicy);
    }

    private static bool InboxAllowed(HttpContext context) =>
        context.RequestServices.GetRequiredService<IOptions<MockOptions>>().Value.OpenInbox
        || HasKey(context);

    private static bool HasKey(HttpContext context) => context.RequestServices.GetRequiredService<DevAccess>().Allows(context.Request);

    private static IResult TranscriptList(HttpContext context)
    {
        if (context.RequestServices.GetService<CallTranscript>() is not { } transcript)
        {
            return Results.NotFound();
        }

        SetHeaders(context, PagePolicy);
        return Results.Content(TranscriptView.ListPage(Shown(context, transcript), HasKey(context)), "text/html; charset=utf-8");
    }

    private static IResult Transcript(HttpContext context, string reference, string? format)
    {
        if (context.RequestServices.GetService<CallTranscript>() is not { } transcript
            || Shown(context, transcript).FirstOrDefault(call => TranscriptView.Reference(call) == reference) is not { } found)
        {
            return Results.NotFound();
        }

        SetHeaders(context, PagePolicy);
        var lines = transcript.For(found.SessionId);
        return format == "text"
            ? Results.Text(TranscriptView.Text(found.SessionId, lines), "text/plain", System.Text.Encoding.UTF8)
            : Results.Content(TranscriptView.CallPage(found, lines), "text/html; charset=utf-8");
    }

    private static IReadOnlyList<TranscriptCall> Shown(HttpContext context, CallTranscript transcript) =>
        HasKey(context) ? transcript.Recent() : [.. transcript.Recent().Where(call => call.Ended)];

    private static IResult UnlockPage(HttpContext context, bool refused)
    {
        using var stream = typeof(DemoConsoleEndpoints).Assembly.GetManifestResourceStream("demo/unlock.html");
        if (stream is null)
        {
            return Results.NotFound();
        }

        using var reader = new StreamReader(stream);
        var html = reader.ReadToEnd().Replace(
            "<!--refused-->",
            refused ? "<p class=\"banner\" role=\"alert\">That key was not accepted.</p>" : string.Empty);
        SetHeaders(context, UnlockPolicy);
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static IResult Asset(HttpContext context, string name, string contentType, string policy)
    {
        var stream = typeof(DemoConsoleEndpoints).Assembly.GetManifestResourceStream("demo/" + name);
        if (stream is null)
        {
            return Results.NotFound();
        }

        SetHeaders(context, policy);
        return Results.Stream(stream, contentType);
    }

    private static void SetHeaders(HttpContext context, string policy)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = policy;
    }
}
