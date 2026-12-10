using Microsoft.Extensions.Options;

namespace VoiceReset.Api.Recovery;

/// <summary>
/// Runs at startup and then on a timer. Whatever a crash, a dropped call or a failed ticket
/// write left unfinished, this brings to its true outcome from the authoritative services.
/// </summary>
public sealed class Reconciler(
    ISessionStore store,
    RecoveryOrchestrator orchestrator,
    IOptions<RecoveryOptions> options,
    TimeProvider time,
    ILogger<Reconciler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.ReconcileInterval, time);
        do
        {
            await RunOnceAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        IReadOnlyList<RecoverySession> open;
        try
        {
            open = await store.ListOpenAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogError("Reconciler could not read the store ({Error})", ex.GetType().Name);
            return;
        }

        foreach (var session in open)
        {
            try
            {
                await orchestrator.ReconcileAsync(session.Id, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError("Session {SessionId}: reconcile failed ({Error})", session.Id, ex.GetType().Name);
            }
        }
    }
}
