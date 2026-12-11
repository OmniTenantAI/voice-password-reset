using System.Security.Cryptography;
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
/// </summary>
public static partial class ResetFormEndpoints
{
    public const string RateLimitPolicy = "reset-form";
    private const int MaxBodyBytes = 8 * 1024;
    private static readonly TimeSpan SubmitTimeout = TimeSpan.FromSeconds(10);

    public static void MapResetForm(this WebApplication app)
    {
        // Validated at startup to be a plain identifier, so it is safe to write into the page's script.
        var linkParameter = app.Services.GetRequiredService<IOptions<EnterpriseOptions>>().Value.LinkTokenParameter;

        app.MapGet("/reset", (HttpContext context) =>
        {
            var token = context.Request.Query[linkParameter].ToString();
            return Page(context, Form(token, notice: null), linkParameter);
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

            var form = await context.Request.ReadFormAsync(ct);
            var token = form["token"].ToString();
            var password = form["newPassword"].ToString();
            var confirmation = form["confirmPassword"].ToString();
            var submissionId = form["submissionId"].ToString();

            if (token.Length is 0 or > 512 || !SubmissionIdPattern().IsMatch(submissionId))
            {
                return Page(context, Message("This link is not valid or has expired.", "Return to your call and tell the agent."));
            }

            if (password.Length is 0 or > 256)
            {
                return Page(context, Form(token, "Enter a new password of at most 256 characters."));
            }

            if (!string.Equals(password, confirmation, StringComparison.Ordinal))
            {
                return Page(context, Form(token, "The two entries do not match."));
            }

            ResetSubmitResult result;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SubmitTimeout);
            try
            {
                // The submission id makes a double click or a browser retry the same request.
                result = await reset.CompleteAsync(token, password, "form:" + submissionId, timeout.Token);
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
                    "Return to your call. The agent will confirm once the reset system reports it complete.")),
                ResetSubmitKind.PolicyViolation => Page(context, Form(token, "That password was not accepted. " + result.Violation!.Description)),
                _ => Page(context, Message("This link is not valid or has expired.", "Return to your call and tell the agent.")),
            };
        }).RequireRateLimiting(RateLimitPolicy);
    }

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
