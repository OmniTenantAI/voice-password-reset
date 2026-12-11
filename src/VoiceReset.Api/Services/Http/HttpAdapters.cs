namespace VoiceReset.Api.Services.Http;

// The three enterprise services over HTTP. Each method is a route, a request body from Wire and a
// reply read by Wire; none of them decides anything. Deadlines and retries belong to the caller,
// which passes the same idempotency key on a retry.

public sealed class HttpIdentityIssuer(EnterpriseClient client, RouteOptions routes) : IIdentityIssuer
{
    public async Task<StartRecoveryResult> StartRecoveryAsync(string accountIdentifier, string idempotencyKey, CancellationToken ct) =>
        client.Read(
            await client.SendAsync(HttpMethod.Post, routes.StartRecovery, Wire.StartRecovery(accountIdentifier), idempotencyKey, ct),
            Wire.ReadStart);

    public async Task<VerifyResult> SubmitCodeAsync(string recoveryId, string code, string idempotencyKey, CancellationToken ct) =>
        client.Read(
            await client.SendAsync(HttpMethod.Post, EnterpriseClient.Route(routes.SubmitCode, recoveryId), Wire.SubmitCode(code), idempotencyKey, ct),
            Wire.ReadVerify);

    public async Task<LinkResult> RequestResetLinkAsync(string recoveryId, string idempotencyKey, CancellationToken ct) =>
        client.Read(
            await client.SendAsync(HttpMethod.Post, EnterpriseClient.Route(routes.RequestResetLink, recoveryId), null, idempotencyKey, ct),
            Wire.ReadLink);

    public async Task CancelAsync(string recoveryId, CancellationToken ct) =>
        client.Read(
            await client.SendAsync(HttpMethod.Post, EnterpriseClient.Route(routes.CancelRecovery, recoveryId), null, null, ct),
            Wire.ReadCancel);
}

public sealed class HttpResetService(EnterpriseClient client, RouteOptions routes) : IResetService
{
    // The link token and the password travel in the body, never in the URL.
    public async Task<ResetSubmitResult> CompleteAsync(string linkToken, string newPassword, string idempotencyKey, CancellationToken ct) =>
        client.Read(
            await client.SendAsync(HttpMethod.Post, routes.CompleteReset, Wire.CompleteReset(linkToken, newPassword), idempotencyKey, ct),
            reply => Wire.ReadComplete(reply, newPassword));

    public async Task<ResetStatus> GetStatusAsync(string recoveryId, CancellationToken ct) =>
        client.Read(
            await client.SendAsync(HttpMethod.Get, EnterpriseClient.Route(routes.ResetStatus, recoveryId), null, null, ct),
            Wire.ReadStatus);
}

public sealed class HttpTicketService(EnterpriseClient client, RouteOptions routes) : ITicketService
{
    public async Task<string> RecordAsync(TicketRequest ticket, string idempotencyKey, CancellationToken ct) =>
        client.Read(
            await client.SendAsync(HttpMethod.Post, routes.RecordTicket, Wire.Ticket(ticket), idempotencyKey, ct),
            Wire.ReadTicket);
}
