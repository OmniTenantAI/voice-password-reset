namespace VoiceReset.Api.Web;

/// <summary>
/// The demo console: a page that stands in for the phone call by pressing the voice agent's
/// tools over the /dev routes. Mapped only where those routes are, so it is absent wherever they
/// are. It handles no password: the reset form opens in a tab of its own.
/// </summary>
public static class DemoConsoleEndpoints
{
    private const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'self'; script-src 'self'; connect-src 'self'; img-src data:; "
        + "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    public static void MapDemoConsole(this WebApplication app)
    {
        app.MapGet("/", () => Results.Redirect("/demo"));
        app.MapGet("/demo", (HttpContext context) => Asset(context, "console.html", "text/html; charset=utf-8"));
        app.MapGet("/demo/console.css", (HttpContext context) => Asset(context, "console.css", "text/css; charset=utf-8"));
        app.MapGet("/demo/console.js", (HttpContext context) => Asset(context, "console.js", "text/javascript; charset=utf-8"));
    }

    private static IResult Asset(HttpContext context, string name, string contentType)
    {
        var stream = typeof(DemoConsoleEndpoints).Assembly.GetManifestResourceStream("demo/" + name);
        if (stream is null)
        {
            return Results.NotFound();
        }

        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        return Results.Stream(stream, contentType);
    }
}
