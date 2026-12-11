using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using VoiceReset.Api.Services.Mock;

namespace VoiceReset.Api.Web;

/// <summary>
/// The key in front of the /dev routes and the demo pages.
///
/// Contract:
/// - With Mocks:DevKey set, a request is let through only if it carries the key in the
///   "x-dev-key" header or the cookie the unlock page sets. Nothing else opens these routes.
/// - Without a key the routes are open. The host refuses to start that way outside Development.
/// - The cookie holds a digest of the key, never the key, and is not readable by script.
/// </summary>
public sealed class DevAccess(IOptions<MockOptions> options)
{
    public const string Header = "x-dev-key";
    public const string CookieName = "voicereset_dev";
    public const int MinKeyLength = 16;

    private readonly byte[]? _key = string.IsNullOrWhiteSpace(options.Value.DevKey) ? null : Encoding.UTF8.GetBytes(options.Value.DevKey);

    private readonly byte[]? _cookie = string.IsNullOrWhiteSpace(options.Value.DevKey)
        ? null
        : Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("voicereset-dev-cookie|" + options.Value.DevKey))));

    public bool Required => _key is not null;

    public bool Allows(HttpRequest request)
    {
        if (_key is null)
        {
            return true;
        }

        if (KeyMatches(request.Headers[Header].ToString()))
        {
            return true;
        }

        return request.Cookies.TryGetValue(CookieName, out var cookie)
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(cookie), _cookie);
    }

    public bool KeyMatches(string? presented) =>
        _key is not null
        && !string.IsNullOrEmpty(presented)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), _key);

    /// <summary>Sets the cookie that stands for the key on later requests from this browser.</summary>
    public void Grant(HttpContext context)
    {
        if (_cookie is null)
        {
            return;
        }

        context.Response.Cookies.Append(CookieName, Encoding.ASCII.GetString(_cookie), new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            MaxAge = TimeSpan.FromDays(7),
            IsEssential = true,
        });
    }
}
