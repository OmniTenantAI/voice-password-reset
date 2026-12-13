using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using VoiceReset.Api.Services;
using VoiceReset.Api.Services.Http;

namespace VoiceReset.Api.Web;

/// <summary>
/// The browser form: the only place a password is entered.
///
/// Contract:
/// - The password goes from the request body to <see cref="IResetService.CompleteAsync"/> and
///   nowhere else. This file writes no log line, and nothing here touches the recovery session,
///   the voice path or a model. The voice side learns the result from the reset service's status.
/// - The page never claims the reset is complete. Only the agent does, from the receipt.
/// - Responses are never cached and never send a Referer, because the link token is in the URL.
/// - A resubmission is the same request only when the submission id, the link and the password
///   are all the same. The same id with another link or password is a new submission.
/// - A body that is not a form this page could have sent is a 400, never an unhandled error.
/// - A script may post the link and the password alone: the page's submission id and the
///   second entry are aids to a person in a browser, not conditions of a reset.
/// </summary>
public static partial class ResetFormEndpoints
{
    public const string RateLimitPolicy = "reset-form";
    private const int MaxBodyBytes = 8 * 1024;
    private const int MaxTokenLength = 512;

    // Per process, so a submission's fingerprint means nothing outside it.
    private static readonly byte[] FingerprintKey = RandomNumberGenerator.GetBytes(32);
    private static readonly TimeSpan SubmitTimeout = TimeSpan.FromSeconds(10);

    public static void MapResetForm(this WebApplication app)
    {
        // Validated at startup to be a plain identifier, so it is safe to write into the page's script.
        var linkParameter = app.Services.GetRequiredService<IOptions<EnterpriseOptions>>().Value.LinkTokenParameter;

        app.MapMethods("/reset", ["GET", "HEAD"], (HttpContext context) =>
        {
            var token = context.Request.Query[linkParameter].ToString();
            return Page(context, Form(token.Length <= MaxTokenLength ? token : string.Empty, notice: null), linkParameter);
        });

        app.MapPost("/reset", async (HttpContext context, IResetService reset, CancellationToken ct) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = MaxBodyBytes;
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

            var token = form["token"].ToString();
            var password = form["newPassword"].ToString();
            var confirmation = form["confirmPassword"].ToString();
            var submissionId = form["submissionId"].ToString();

            if (token.Length is 0 or > MaxTokenLength)
            {
                return Page(context, Message("This link is not valid or has expired.", "Return to your call and tell the agent."));
            }

            // A client that did not send the page's own id (a script, not a browser) is served as
            // one submission of its own. Only the link decides whether a link is valid.
            if (!SubmissionIdPattern().IsMatch(submissionId))
            {
                submissionId = Guid.NewGuid().ToString("N");
            }

            if (password.Length is 0 or > 256)
            {
                return Page(context, Form(token, "Enter a new password of at most 256 characters."));
            }

            // The second entry guards against a typo. A client that sends none has none to compare.
            if (form.ContainsKey("confirmPassword") && !string.Equals(password, confirmation, StringComparison.Ordinal))
            {
                return Page(context, Form(token, "The two entries do not match."));
            }

            ResetSubmitResult result;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SubmitTimeout);
            try
            {
                // A double click or a browser retry is the same request; an edited form is not.
                result = await reset.CompleteAsync(token, password, $"form:{submissionId}:{Fingerprint(token, password)}", timeout.Token);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return Page(context, Message(
                    "We could not confirm what happened.",
                    "Please do not submit again. Return to your call: the agent is checking with the reset system and will tell you the result."));
            }

            return result.Kind switch
            {
                ResetSubmitKind.Completed => Page(context, Message(
                    "Your new password was submitted.",
                    "You can close this tab. Return to your call: the agent will confirm once the reset system reports it complete.")),
                ResetSubmitKind.PolicyViolation => Page(context, Form(token, "That password was not accepted. " + result.Violation!.Description)),
                _ => Page(context, Message("This link is not valid or has expired.", "Return to your call and tell the agent.")),
            };
        }).RequireRateLimiting(RateLimitPolicy);
    }

    private static string Fingerprint(string token, string password) =>
        Convert.ToHexString(HMACSHA256.HashData(FingerprintKey, Encoding.UTF8.GetBytes(token + "\0" + password)))[..16];

    private static IResult Page(HttpContext context, string body, string linkParameter = "token")
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers.Pragma = "no-cache";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy =
            $"default-src 'none'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex">
            <title>Reset your password</title>
            <style nonce="{{nonce}}">
              body { font-family: system-ui, sans-serif; max-width: 28rem; margin: 3rem auto; padding: 0 1rem; line-height: 1.5; }
              label { display: block; margin-top: 1rem; font-weight: 600; }
              input[type=password] { width: 100%; padding: .6rem; font-size: 1rem; box-sizing: border-box; }
              button { margin-top: 1.5rem; padding: .7rem 1.2rem; font-size: 1rem; }
              .notice { border-left: 4px solid #b00020; padding: .5rem .75rem; background: #fdecee; }
            </style>
            </head>
            <body>
            <main>
            {{body}}
            </main>
            <script nonce="{{nonce}}">
              // Take the token from the URL fragment if the link carries it there, then remove
              // it from the address bar so it does not stay in history or get copied.
              (function () {
                var field = document.getElementById('token');
                var fragment = new URLSearchParams(location.hash.slice(1)).get('{{linkParameter}}');
                if (field && !field.value && fragment) { field.value = fragment; }
                if (location.search || location.hash) { history.replaceState(null, '', location.pathname); }
              })();
            </script>
            </body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static string Form(string token, string? notice)
    {
        var encode = HtmlEncoder.Default;
        var noticeHtml = notice is null ? string.Empty : $"""<p class="notice" role="alert">{encode.Encode(notice)}</p>""";
        var submissionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        return $"""
            <h1>Reset your password</h1>
            <p>Type your new password here. Do not say it on the call: the agent will never ask for it.</p>
            {noticeHtml}
            <form method="post" action="/reset" autocomplete="off">
              <input type="hidden" id="token" name="token" value="{encode.Encode(token)}">
              <input type="hidden" name="submissionId" value="{submissionId}">
              <label for="newPassword">New password</label>
              <input type="password" id="newPassword" name="newPassword" autocomplete="new-password" required maxlength="256">
              <label for="confirmPassword">Type it again</label>
              <input type="password" id="confirmPassword" name="confirmPassword" autocomplete="new-password" required maxlength="256">
              <button type="submit">Reset password</button>
            </form>
            """;
    }

    private static string Message(string heading, string detail)
    {
        var encode = HtmlEncoder.Default;
        return $"""
            <h1>{encode.Encode(heading)}</h1>
            <p>{encode.Encode(detail)}</p>
            """;
    }

    [GeneratedRegex("^[A-Fa-f0-9]{32}$")]
    private static partial Regex SubmissionIdPattern();
}
