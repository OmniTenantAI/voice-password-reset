using System.Text.Json;
using VoiceReset.Api.Recovery;
using VoiceReset.Api.Services.Mock;
using VoiceReset.Api.Voice;

namespace VoiceReset.Api.Web;

/// <summary>
/// Stand-in mode only, and only when Mocks:DevEndpoints is set. Drives the same tool surface the
/// voice agent uses, and shows the stand-in inbox, so the journey can be run and restarted
/// without telephony. These routes have no authentication of their own.
/// </summary>
public static class DevEndpoints
{
    public static void MapDevEndpoints(this WebApplication app)
    {
        var dev = app.MapGroup("/dev");

        dev.MapGet("/inbox/{account}", (string account, MockEnterprise enterprise) => enterprise.ReadInbox(account));

        dev.MapGet("/tickets", (MockTicketService tickets) =>
            tickets.Tickets.Select(t => new { t.Reference, t.Ticket.SessionId, Outcome = t.Ticket.Outcome.ToString(), t.Ticket.Reason, t.Ticket.ReceiptId }));

        dev.MapPost("/calls", async (RecoveryOrchestrator orchestrator, CancellationToken ct) =>
        {
            var session = await orchestrator.BeginCallAsync("dev-" + Guid.NewGuid().ToString("N"), ct);
            return new { sessionId = session.Id };
        });

        dev.MapPost("/calls/{sessionId}/tools/{name}", async (
            string sessionId, string name, HttpRequest request, ToolDispatcher tools, RecoveryOrchestrator orchestrator, CancellationToken ct) =>
        {
            if (await orchestrator.GetStateAsync(sessionId, ct) is null)
            {
                return Results.NotFound();
            }

            JsonElement arguments = default;
            if (request.ContentLength > 0)
            {
                arguments = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: ct);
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

        dev.MapGet("/calls/{sessionId}", async (string sessionId, ISessionStore store, CancellationToken ct) =>
            await store.GetAsync(sessionId, ct) is { } session
                ? Results.Ok(new
                {
                    state = session.State.ToString(),
                    session.CallActive,
                    outcome = session.Outcome?.ToString(),
                    session.CloseReason,
                    session.TicketSettled,
                    session.TicketReference,
                })
                : Results.NotFound());
    }
}
