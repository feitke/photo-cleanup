using Microsoft.EntityFrameworkCore;
using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Options;
using PhotoCleanup.Core.Pipeline;
using PhotoCleanup.Core.Video;
using PhotoCleanup.Web.Services;

namespace PhotoCleanup.Web.Endpoints;

/// <summary>
/// Plain-HTTP diagnostics that work without any JavaScript.
///
/// These exist because a Blazor page can fail in a way that is completely silent: if the
/// interactive circuit does not start, the prerendered HTML still renders perfectly and buttons
/// simply do nothing. Being able to drive and observe the scan from the address bar separates
/// "the server is broken" from "the browser never connected" in one step.
/// </summary>
public static class DiagnosticEndpoints
{
    public static void MapDiagnostics(this WebApplication app)
    {
        // Is the UI actually interactive? Checks the script whose absence silently disables
        // every button on every page.
        app.MapGet("/_diag/status", async (
            PhotoCleanupOptions options,
            IConfiguration config,
            FfmpegLocator ffmpeg,
            IWebHostEnvironment env,
            ScanCoordinator scan,
            HttpContext http,
            CancellationToken ct) =>
        {
            var cs = config.GetConnectionString("PhotoCleanup") ?? "(not configured)";
            var issues = await ScanPreflight.RunAsync(options, cs, ct);

            var blazorScript = $"{http.Request.Scheme}://{http.Request.Host}/_framework/blazor.web.js";

            return Results.Json(new
            {
                environment = env.EnvironmentName,
                interactivity = new
                {
                    checkThisUrlReturns200 = blazorScript,
                    note = "If that URL 404s, the UI renders but no button works."
                },
                roots = options.Roots.Select(r => new
                {
                    path = r,
                    exists = Directory.Exists(Path.GetFullPath(r))
                }),
                placeholderPolicy = options.PlaceholderPolicy.ToString(),
                ffmpeg = new { available = ffmpeg.IsAvailable, status = ffmpeg.StatusMessage },
                preflight = issues.Select(i => new { i.Title, i.Detail, i.IsFatal }),
                readyToScan = !issues.Any(i => i.IsFatal),
                scan = new { stage = scan.Progress.Stage.ToString(), scan.Progress.Message, scan.IsRunning }
            });
        });

        // Where the catalogue's rows actually came from. Answers "why do the dashboard numbers not
        // match what the scan reported" directly, instead of by inference.
        app.MapGet("/_diag/stats", async (
            IDbContextFactory<PhotoCleanupDbContext> dbFactory,
            PhotoCleanupOptions options,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);

            var configured = options.Roots
                .Select(r => Path.GetFullPath(r))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var perRoot = await db.Roots.AsNoTracking().Select(r => new
            {
                r.RootId,
                r.Path,
                r.LastScanUtc,
                total = db.Files.Count(f => f.RootId == r.RootId),
                live = db.Files.Count(f => f.RootId == r.RootId && !f.IsMissing),
                missing = db.Files.Count(f => f.RootId == r.RootId && f.IsMissing),
                placeholders = db.Files.Count(f => f.RootId == r.RootId && f.IsPlaceholder && !f.IsMissing),
                hashed = db.Files.Count(f => f.RootId == r.RootId && f.Sha256 != null),
                quarantined = db.Files.Count(f => f.RootId == r.RootId && f.IsQuarantined)
            }).ToListAsync(ct);

            var byState = await db.Files.AsNoTracking()
                .GroupBy(f => f.ScanState)
                .Select(g => new { state = g.Key.ToString(), count = g.Count() })
                .ToListAsync(ct);

            var groups = await db.DupGroups.AsNoTracking()
                .GroupBy(g => g.GroupType)
                .Select(g => new
                {
                    type = g.Key.ToString(),
                    pending = g.Count(x => x.ResolvedUtc == null),
                    approved = g.Count(x => x.ResolvedUtc == null && x.ApprovedUtc != null),
                    resolved = g.Count(x => x.ResolvedUtc != null)
                }).ToListAsync(ct);

            return Results.Json(new
            {
                roots = perRoot.Select(r => new
                {
                    r.RootId, r.Path, r.LastScanUtc, r.total, r.live, r.missing,
                    r.placeholders, r.hashed, r.quarantined,
                    stillConfigured = configured.Contains(r.Path)
                }),
                staleRootWarning =
                    perRoot.Any(r => !configured.Contains(r.Path))
                        ? "The catalogue contains folders that are no longer in appsettings.json. " +
                          "Their files still count towards the dashboard totals."
                        : null,
                filesByScanState = byState,
                duplicateGroups = groups,
                totals = new
                {
                    allRows = await db.Files.CountAsync(ct),
                    live = await db.Files.CountAsync(f => !f.IsMissing, ct),
                    hashed = await db.Files.CountAsync(f => f.Sha256 != null, ct),
                    unhashedGroupMembers = await db.Files
                        .Where(f => f.Sha256 == null && !f.IsPlaceholder && !f.IsMissing)
                        .CountAsync(f => db.DupMembers.Any(m => m.FileId == f.FileId
                                                             && m.Group!.ResolvedUtc == null), ct)
                }
            });
        });

        // Start a scan without the UI. ?full=true also clears cached fingerprints first.
        app.MapGet("/_diag/scan/start", (ScanCoordinator scan, bool? full) =>
            Results.Json(new { started = scan.Start(full ?? false), running = scan.IsRunning }));

        // Drop catalogue rows for folders no longer listed in appsettings.json, so they stop
        // contributing to the dashboard totals. Rows referenced by a quarantine action are kept.
        app.MapGet("/_diag/forget-stale-roots", async (
            IDbContextFactory<PhotoCleanupDbContext> dbFactory,
            PhotoCleanupOptions options,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var maintenance = new PhotoCleanup.Core.Pipeline.CatalogueMaintenance(
                db, loggerFactory.CreateLogger<PhotoCleanup.Core.Pipeline.CatalogueMaintenance>());
            var (roots, files) = await maintenance.ForgetUnconfiguredRootsAsync(options.Roots, ct);
            return Results.Json(new { rootsRemoved = roots, fileRowsRemoved = files });
        });

        // Poll it without the UI.
        app.MapGet("/_diag/scan/progress", (ScanCoordinator scan) => Results.Json(new
        {
            stage = scan.Progress.Stage.ToString(),
            scan.Progress.Message,
            scan.Progress.Processed,
            scan.Progress.Total,
            scan.Progress.Percent,
            scan.Progress.FilesSeen,
            scan.Progress.PlaceholdersSkipped,
            scan.Progress.GroupsFound,
            scan.Progress.Error,
            running = scan.IsRunning,
            log = scan.Progress.Snapshot()
                       .Select(e => $"{e.AtUtc.ToLocalTime():HH:mm:ss} {(e.IsWarning ? "! " : "")}{e.Text}")
        }));
    }
}
