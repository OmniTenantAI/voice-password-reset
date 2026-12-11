using System.Text.Json;
using Microsoft.Extensions.Options;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services.Mock;
using VoiceReset.Api.Voice;

namespace VoiceReset.Api.Web;

/// <summary>
/// Stand-in mode only, and only when Mocks:DevEndpoints is set. Drives the same tool surface the
/// voice agent uses, and shows the stand-in inbox, so the journey can be run and restarted
/// without telephony. These routes have no authentication of their own, and the session view
/// shows what a caller must never learn (whether the account exists).
/// </summary>
public static class DevEndpoints
{
    public static void MapDevEndpoints(this WebApplication app)
    {
        var dev = app.MapGroup("/dev");

        dev.MapGet("/inbox/{account}", (string account, MockEnterprise enterprise) => enterprise.ReadInbox(account));

        dev.MapGet("/accounts", (MockEnterprise enterprise) =>
            enterprise.Accounts.Select(account => new { account.Identifier, account.Locked }));

        dev.MapGet("/tickets", (MockTicketService tickets) =>
            tickets.Tickets.Select(t => new { t.Reference, t.Ticket.SessionId, Outcome = t.Ticket.Outcome.ToString(), t.Ticket.Reason, t.Ticket.ReceiptId }));

        // The tool surface exactly as the model is given it.
        dev.MapGet("/tools", () => ToolDispatcher.Tools);

        dev.MapPost("/calls", async (RecoveryOrchestrator orchestrator, CancellationToken ct) =>
        {
            var session = await orchestrator.BeginCallAsync("dev-" + Guid.NewGuid().ToString("N"), ct);
            return new { sessionId = session.Id, startedAt = session.CreatedAt, greeting = AgentPrompt.Greeting };
        });

        dev.MapPost("/calls/{sessionId}/tools/{name}", async (
            string sessionId, string name, HttpRequest request, ToolDispatcher tools, RecoveryOrchestrator orchestrator, CancellationToken ct) =>
        {
            if (await orchestrator.GetStateAsync(sessionId, ct) is null)
            {
                return Results.NotFound();
            }

            // Read rather than trust Content-Length: a chunked body has none.
            JsonElement arguments = default;
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(ct);
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    arguments = JsonSerializer.Deserialize<JsonElement>(body);
                }
                catch (JsonException)
                {
                    return Results.BadRequest();
                }
            }

            await orchestrator.HeartbeatAsync(sessionId, ct);
            var outcome = await tools.InvokeAsync(sessionId, name, arguments, ct);
            return Results.Ok(new { status = outcome.Status, guidance = outcome.Guidance, endCall = outcome.EndCall });
        });

        dev.MapPost("/calls/{sessionId}/hangup", async (string sessionId, RecoveryOrchestrator orchestrator, CancellationToken ct) =>
        {
            if (await orchestrator.GetStateAsync(sessionId, ct) is null)
            {
                return Results.NotFound();
            }

            await orchestrator.CallEndedAsync(sessionId, ct);
            return Results.NoContent();
        });

        dev.MapGet("/calls/{sessionId}", async (string sessionId, ISessionStore store, IOptions<RecoveryOptions> options, CancellationToken ct) =>
            await store.GetAsync(sessionId, ct) is { } session
                ? Results.Ok(new
                {
                    state = session.State.ToString(),
                    session.CallActive,
                    session.AccountIdentifier,
                    session.Decoy,
                    session.ChallengesIssued,
                    maxChallenges = options.Value.MaxChallengesPerCall,
                    codeExpiresAt = session.CodeSentAt + options.Value.CodeLifetime,
                    linkExpiresAt = session.LinkSentAt + options.Value.LinkLifetime,
                    outcome = session.Outcome?.ToString(),
                    session.CloseReason,
                    session.ReceiptId,
                    session.Unlocked,
                    session.TicketSettled,
                    session.TicketReference,
                })
                : Results.NotFound());
    }
}
