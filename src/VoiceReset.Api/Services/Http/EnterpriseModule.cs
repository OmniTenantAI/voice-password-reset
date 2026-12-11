using VoiceReset.Api.Services.Mock;

namespace VoiceReset.Api.Services.Http;

/// <summary>
/// Where the interviewer's mock enterprise services are. A service with a BaseUrl is called over
/// HTTP; one without is served by its in-process stand-in, and only if Mocks:Enabled allows that.
/// AuthValue is a secret: supply it from a secret store, never from a settings file.
/// </summary>
public sealed class EnterpriseOptions
{
    public const string Section = "Enterprise";

    public EndpointOptions Identity { get; set; } = new();

    public EndpointOptions Reset { get; set; } = new();

    public EndpointOptions Tickets { get; set; } = new();

    /// <summary>Header that carries the idempotency key on every mutating call.</summary>
    public string IdempotencyHeader { get; set; } = "Idempotency-Key";

    /// <summary>
    /// Permit http:// to a host other than this machine. For an isolated test network only: the
    /// new password travels on the connection to the reset backend.
    /// </summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>
    /// Name of the query or fragment parameter that carries the token in the issuer's reset link.
    /// The form at /reset reads the token from it.
    /// </summary>
    public string LinkTokenParameter { get; set; } = "token";

    public RouteOptions Routes { get; set; } = new();
}

public sealed class EndpointOptions
{
    public string? BaseUrl { get; set; }

    /// <summary>Header the credential is sent in, for example Authorization or x-api-key.</summary>
    public string AuthHeader { get; set; } = "Authorization";

    /// <summary>The header's whole value, for example "Bearer ..." or an API key. Secret.</summary>
    public string? AuthValue { get; set; }
}

/// <summary>
/// Paths under each service's BaseUrl. The defaults are this service's guess; the mock contract
/// decides. {recoveryId} is replaced with the issuer's recovery handle, URL-escaped.
/// </summary>
public sealed class RouteOptions
{
    public string StartRecovery { get; set; } = "recoveries";

    public string SubmitCode { get; set; } = "recoveries/{recoveryId}/verify";

    public string RequestResetLink { get; set; } = "recoveries/{recoveryId}/reset-link";

    public string CancelRecovery { get; set; } = "recoveries/{recoveryId}/cancel";

    public string CompleteReset { get; set; } = "resets/complete";

    public string ResetStatus { get; set; } = "resets/{recoveryId}";

    public string RecordTicket { get; set; } = "tickets";
}

/// <summary>Which services run as in-process stand-ins in this host.</summary>
public sealed record EnterprisePlan(bool StandInRecovery, bool StandInTickets);

public static class EnterpriseModule
{
    public const string ClientName = "enterprise";

    /// <summary>
    /// Registers the issuer, the reset backend and the ticket service, each as an HTTP adapter
    /// when its BaseUrl is configured and otherwise as a stand-in. Refuses to start when a service
    /// has neither, when the issuer and the reset backend are not configured together, or when a
    /// BaseUrl would send the password over plain http to another machine.
    /// </summary>
    public static EnterprisePlan AddEnterprise(this IServiceCollection services, IConfiguration configuration, MockOptions mocks)
    {
        var options = configuration.GetSection(EnterpriseOptions.Section).Get<EnterpriseOptions>() ?? new EnterpriseOptions();
        services.Configure<EnterpriseOptions>(configuration.GetSection(EnterpriseOptions.Section));

        // The name is written into the form's page, so it is held to a plain identifier.
        if (options.LinkTokenParameter is not { Length: > 0 and <= 64 } parameter
            || !parameter.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
        {
            throw new InvalidOperationException("Enterprise:LinkTokenParameter must be 1 to 64 letters, digits, '_', '-' or '.'.");
        }

        var identity = !string.IsNullOrWhiteSpace(options.Identity.BaseUrl);
        var reset = !string.IsNullOrWhiteSpace(options.Reset.BaseUrl);
        var tickets = !string.IsNullOrWhiteSpace(options.Tickets.BaseUrl);

        if (identity != reset)
        {
            // A reset is found by the issuer's recovery handle, so one cannot be real and the other a stand-in.
            throw new InvalidOperationException(
                "Enterprise:Identity:BaseUrl and Enterprise:Reset:BaseUrl go together. Set both, or neither.");
        }

        var missing = new[] { (identity, "Identity and Reset"), (tickets, "Tickets") }.Where(s => !s.Item1).Select(s => s.Item2).ToArray();
        if (missing.Length > 0 && !mocks.Enabled)
        {
            throw new InvalidOperationException(
                $"No service is configured for {string.Join(" or ", missing)}. Set its Enterprise:<service>:BaseUrl, or Mocks:Enabled=true to use the in-process stand-ins.");
        }

        // No redirect is followed: a redirect would carry the credential, or the password, to another host.
        services.AddHttpClient(ClientName)
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            })
            .RemoveAllLoggers();

        if (identity)
        {
            Validate("Identity", options.Identity, options.AllowInsecureHttp);
            Validate("Reset", options.Reset, options.AllowInsecureHttp);
            services.AddSingleton<IIdentityIssuer>(provider => new HttpIdentityIssuer(Client(provider, options.Identity, options), options.Routes));
            services.AddSingleton<IResetService>(provider => new HttpResetService(Client(provider, options.Reset, options), options.Routes));
        }
        else
        {
            services.AddSingleton<MockEnterprise>();
            services.AddSingleton<IIdentityIssuer>(provider => provider.GetRequiredService<MockEnterprise>());
            services.AddSingleton<IResetService>(provider => provider.GetRequiredService<MockEnterprise>());
        }

        if (tickets)
        {
            Validate("Tickets", options.Tickets, options.AllowInsecureHttp);
            services.AddSingleton<ITicketService>(provider => new HttpTicketService(Client(provider, options.Tickets, options), options.Routes));
        }
        else
        {
            services.AddSingleton<MockTicketService>();
            services.AddSingleton<ITicketService>(provider => provider.GetRequiredService<MockTicketService>());
        }

        return new EnterprisePlan(StandInRecovery: !identity, StandInTickets: !tickets);
    }

    private static EnterpriseClient Client(IServiceProvider provider, EndpointOptions endpoint, EnterpriseOptions options) => new(
        provider.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName),
        endpoint,
        options.IdempotencyHeader,
        provider.GetRequiredService<ILogger<EnterpriseClient>>());

    // The messages name the setting, never its value: a URL can carry a credential.
    private static void Validate(string name, EndpointOptions endpoint, bool allowInsecureHttp)
    {
        if (!Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var url)
            || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException($"Enterprise:{name}:BaseUrl is not an absolute http or https URL.");
        }

        if (url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            throw new InvalidOperationException($"Enterprise:{name}:BaseUrl must not carry credentials, a query or a fragment.");
        }

        if (url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback && !allowInsecureHttp)
        {
            throw new InvalidOperationException(
                $"Enterprise:{name}:BaseUrl must be https. Enterprise:AllowInsecureHttp=true permits http inside an isolated test network.");
        }
    }
}
