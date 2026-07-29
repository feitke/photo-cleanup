using Microsoft.EntityFrameworkCore;
using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Options;
using PhotoCleanup.Core.Pipeline;

namespace PhotoCleanup.Web.Services;

/// <summary>
/// Owns the single background scan. A singleton so the UI can attach to a run already in progress,
/// navigate away and come back - Blazor Server circuits come and go, the scan does not.
/// </summary>
public sealed class ScanCoordinator(
    IDbContextFactory<PhotoCleanupDbContext> dbFactory,
    PhotoCleanupOptions options,
    IConfiguration configuration,
    ILoggerFactory loggerFactory)
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _running;

    public ScanProgress Progress { get; } = new();
    public bool IsRunning => _running is { IsCompleted: false };

    /// <summary>Raised on every progress update so open pages can re-render.</summary>
    public event Action? Changed;

    /// <summary>
    /// Starts a scan. With <paramref name="fullRescan"/> the catalogue's cached state is cleared
    /// first, so perceptual fingerprints are recomputed and rows previously flagged as missing are
    /// reconsidered. Quarantine history is never touched.
    /// </summary>
    public bool Start(bool fullRescan = false)
    {
        lock (_gate)
        {
            if (IsRunning) return false;

            // Reset synchronously, before returning to the caller, so the UI changes the instant
            // the button is clicked rather than whenever the first background update happens to
            // arrive. "Did my click register?" should never be a question the user has to ask.
            Progress.Reset();

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var cs = configuration.GetConnectionString("PhotoCleanup")!;
            var pipeline = new ScanPipeline(dbFactory, options, cs, loggerFactory);

            _running = Task.Run(async () =>
            {
                if (fullRescan)
                {
                    Progress.Log("Full rescan requested: clearing cached fingerprints and " +
                                 "missing flags so everything is re-evaluated.");
                    NotifyChanged();

                    await using var db = await dbFactory.CreateDbContextAsync(token);
                    var maintenance = new CatalogueMaintenance(
                        db, loggerFactory.CreateLogger<CatalogueMaintenance>());
                    var reset = await maintenance.PrepareFullRescanAsync(token);

                    Progress.Log(
                        $"Cleared {reset.PerceptualHashesCleared:N0} fingerprint(s), " +
                        $"{reset.MissingFlagsCleared:N0} missing flag(s) and " +
                        $"{reset.GroupsRemoved:N0} unresolved group(s).");
                    NotifyChanged();
                }

                await pipeline.RunAsync(Progress, NotifyChanged, token);
            }, token);
        }

        NotifyChanged();
        return true;
    }

    public void Cancel()
    {
        Progress.Log("Cancellation requested.", isWarning: true);
        _cts?.Cancel();
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        // A subscriber whose circuit has gone away must never take down the scan.
        try { Changed?.Invoke(); } catch { }
    }
}
