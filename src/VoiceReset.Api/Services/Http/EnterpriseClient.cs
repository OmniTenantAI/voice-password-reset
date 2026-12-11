using System.Net.Http.Json;
using System.Text.Json;

namespace VoiceReset.Api.Services.Http;

/// <summary>A reply from an enterprise service: its HTTP status and, when it sent one, its JSON object.</summary>
public readonly record struct Reply(int Status, JsonElement Body)
{
    public bool IsSuccess => Status is >= 200 and < 300;
}

/// <summary>
/// The service answered, but not in a shape <see cref="Wire"/> understands. Thrown instead of
/// guessing, so an unreadable reply is never taken for a result. The message carries the
/// operation and the HTTP status only, never the reply's content.
/// </summary>
public sealed class EnterpriseContractException(string operation, int httpStatus)
    : Exception($"Unexpected reply to {operation} (HTTP {httpStatus}).")
{
    public string Operation { get; } = operation;

    public int HttpStatus { get; } = httpStatus;
}

/// <summary>
/// One enterprise service over HTTP. Sends the credential and the idempotency key as headers and
/// the payload as JSON; nothing secret goes in a URL. A 5xx or 408 throws, so the caller's retry
/// (with the same idempotency key) applies. Logs the operation and the HTTP status of a reply it
/// could not read, and nothing else.
/// </summary>
public sealed class EnterpriseClient
{
    private const int MaxReplyBytes = 64 * 1024;

    private readonly HttpClient _http;
    private readonly Uri _baseUrl;
    private readonly EndpointOptions _endpoint;
    private readonly string _idempotencyHeader;
    private readonly ILogger _log;

    public EnterpriseClient(HttpClient http, EndpointOptions endpoint, string idempotencyHeader, ILogger<EnterpriseClient> log)
    {
        _http = http;
        _endpoint = endpoint;
        _idempotencyHeader = idempotencyHeader;
        _log = log;
        _baseUrl = new Uri(endpoint.BaseUrl!.TrimEnd('/') + "/");
    }

    public async Task<Reply> SendAsync(HttpMethod method, string route, object? body, string? idempotencyKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUrl, route.TrimStart('/')));
        if (!string.IsNullOrEmpty(_endpoint.AuthValue))
        {
            request.Headers.TryAddWithoutValidation(_endpoint.AuthHeader, _endpoint.AuthValue);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation(_idempotencyHeader, idempotencyKey);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var status = (int)response.StatusCode;
        if (status is >= 500 or 408)
        {
            throw new HttpRequestException("The enterprise service is unavailable.", null, response.StatusCode);
        }

        return new Reply(status, await ReadObjectAsync(response.Content, ct));
    }

    /// <summary>Reads a reply with <paramref name="reader"/>, logging the fact (not the content) when it cannot.</summary>
    public T Read<T>(Reply reply, Func<Reply, T> reader)
    {
        try
        {
            return reader(reply);
        }
        catch (EnterpriseContractException ex)
        {
            _log.LogWarning("Enterprise service: unexpected reply to {Operation} (HTTP {Status})", ex.Operation, ex.HttpStatus);
            throw;
        }
    }

    public static string Route(string template, string recoveryId) =>
        template.Replace("{recoveryId}", Uri.EscapeDataString(recoveryId), StringComparison.Ordinal);

    private static async Task<JsonElement> ReadObjectAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxReplyBytes];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        if (read == 0)
        {
            return default;
        }

        try
        {
            var json = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, read));
            return json.ValueKind == JsonValueKind.Object ? json : default;
        }
        catch (JsonException)
        {
            // Not JSON, or longer than the cap: treated as no body.
            return default;
        }
    }
}
