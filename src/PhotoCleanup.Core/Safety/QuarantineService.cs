using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Hashing;
using PhotoCleanup.Core.Options;
using PhotoCleanup.Core.Util;

namespace PhotoCleanup.Core.Safety;

public sealed record QuarantineOutcome(int Moved, int Skipped, long BytesReclaimed, List<string> Warnings);

/// <summary>
/// Executes an approved delete plan. "Delete" here never means File.Delete - it means moving the
/// file into a dated quarantine folder alongside a JSON manifest that records where it came from
/// and what it hashed to. Restoring is a manifest replay; permanently removing it is a separate,
/// explicit action the user has to take later.
///
/// Keeping the quarantine inside the OneDrive-synced tree is intentional: the quarantined copies
/// are then themselves backed up, and OneDrive's own recycle bin becomes a further backstop.
///
/// The context is created per operation from a factory rather than injected. Moving thousands of
/// files takes minutes, and a Blazor circuit's scoped DbContext can be disposed underneath a
/// long-running call - which is exactly what happened: a 2,257-file cleanup completed the moves and
/// then threw ObjectDisposedException while marking the groups resolved, leaving the database out
/// of step with the disk.
/// </summary>
public sealed class QuarantineService(
    IDbContextFactory<PhotoCleanupDbContext> dbFactory,
    PhotoCleanupOptions options,
    ILogger<QuarantineService> logger)
{
    public async Task<QuarantineOutcome> ExecuteAsync(DeletePlan plan, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var roots = await db.Roots.AsNoTracking().ToListAsync(ct);
        var rootPaths = roots.Select(r => r.Path).ToList();

        var ids = plan.Items.Select(i => i.FileId)
                            .Concat(plan.Groups.SelectMany(g => g.AllMemberFileIds))
                            .Distinct().ToList();

        var files = await db.Files.Include(f => f.ImageMeta)
                                  .Where(f => ids.Contains(f.FileId))
                                  .ToDictionaryAsync(f => f.FileId, ct);

        // Revalidate against freshly loaded state. The plan may have been sitting on screen for a
        // while, and the validator is cheap compared with being wrong.
        DeletePlanValidator.Validate(plan, files, rootPaths).ThrowIfInvalid();

        var batchFolder = Path.Combine(
            ResolveQuarantineRoot(rootPaths),
            DateTime.Now.ToString("yyyy-MM-dd_HHmmss"));
        Directory.CreateDirectory(LongPath.Prefix(batchFolder));

        var warnings = new List<string>();
        var manifest = new List<ManifestEntry>();
        var moved = 0;
        long bytes = 0;

        foreach (var item in plan.Items)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[item.FileId];
            var source = item.FullPath;

            try
            {
                // --- Verify-then-move -------------------------------------------------------
                // Re-check the file immediately before touching it. If anything changed since the
                // scan - edited, replaced, already gone - skip it rather than guess.
                var info = new FileInfo(LongPath.Prefix(source));
                if (!info.Exists)
                {
                    warnings.Add($"Skipped (no longer on disk): {item.RelativePath}");
                    file.IsMissing = true;
                    continue;
                }

                if (info.Length != file.SizeBytes)
                {
                    warnings.Add($"Skipped (size changed since scan): {item.RelativePath}");
                    continue;
                }

                var liveHash = await FileHasher.ComputeSha256Async(source, ct);
                if (file.Sha256 is null || !liveHash.SequenceEqual(file.Sha256))
                {
                    warnings.Add($"Skipped (content changed since scan): {item.RelativePath}");
                    continue;
                }

                // Re-assert the last-copy invariant for this specific group, right now, against
                // what is actually still on disk. Belt and braces over the plan-level check.
                var group = plan.Groups.First(g => g.GroupId == item.GroupId);
                var survivorOnDisk = group.AllMemberFileIds
                    .Where(id => id != item.FileId && !plan.Items.Any(p => p.FileId == id))
                    .Select(id => files.GetValueOrDefault(id))
                    .Any(f => f is not null && File.Exists(LongPath.Prefix(
                        Path.Combine(roots.First(r => r.RootId == f.RootId).Path, f.RelativePath))));

                if (!survivorOnDisk)
                {
                    warnings.Add($"REFUSED (would leave group {item.GroupId} with no file on disk): {item.RelativePath}");
                    continue;
                }

                // --- Move -------------------------------------------------------------------
                var destination = Path.Combine(batchFolder, $"{item.FileId}_{file.FileName}");
                Directory.CreateDirectory(LongPath.Prefix(Path.GetDirectoryName(destination)!));

                // Log the intent BEFORE performing it, so a crash mid-move still leaves a trail.
                var action = new ActionRecord
                {
                    FileId = file.FileId,
                    ActionType = ActionType.Quarantine,
                    OriginalPath = source,
                    QuarantinePath = destination,
                    SizeBytes = file.SizeBytes,
                    Sha256AtAction = liveHash,
                    PerformedUtc = DateTime.UtcNow
                };
                db.Actions.Add(action);
                await db.SaveChangesAsync(ct);

                File.Move(LongPath.Prefix(source), LongPath.Prefix(destination), overwrite: false);

                file.IsQuarantined = true;
                moved++;
                bytes += file.SizeBytes;

                manifest.Add(new ManifestEntry(file.FileId, source, destination, file.SizeBytes,
                    Convert.ToHexString(liveHash), action.PerformedUtc));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to quarantine {Path}", source);
                warnings.Add($"Failed: {item.RelativePath} - {ex.Message}");
            }
        }

        foreach (var g in plan.Groups)
        {
            var grp = await db.DupGroups.FindAsync([g.GroupId], ct);
            if (grp is not null) grp.ResolvedUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);

        await File.WriteAllTextAsync(
            LongPath.Prefix(Path.Combine(batchFolder, "manifest.json")),
            JsonSerializer.Serialize(manifest, ManifestJson), ct);

        logger.LogInformation("Quarantined {Moved} file(s), {Bytes} bytes, into {Folder}",
            moved, bytes, batchFolder);

        return new QuarantineOutcome(moved, plan.Items.Count - moved, bytes, warnings);
    }

    /// <summary>Puts a quarantined file back exactly where it came from, refusing if the original
    /// path is occupied or the bytes no longer match what was recorded at quarantine time.</summary>
    public async Task<string?> RestoreAsync(long actionId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var error = await RestoreCoreAsync(db, actionId, ct);
        if (error is null) await db.SaveChangesAsync(ct);
        return error;
    }

    /// <summary>Restores one action using a caller-supplied context, so a bulk restore does not
    /// open and dispose a connection per file.</summary>
    private async Task<string?> RestoreCoreAsync(
        PhotoCleanupDbContext db, long actionId, CancellationToken ct)
    {
        var action = await db.Actions.Include(a => a.File)
                                     .FirstOrDefaultAsync(a => a.ActionId == actionId, ct);

        if (action is null) return "Action not found.";
        if (action.ActionType != ActionType.Quarantine) return "Action is not a quarantine.";
        if (action.RestoredUtc is not null) return "Already restored.";
        if (action.PurgedUtc is not null) return "File was purged and cannot be restored.";
        if (action.QuarantinePath is null || !File.Exists(LongPath.Prefix(action.QuarantinePath)))
            return "Quarantined file is no longer present.";

        if (File.Exists(LongPath.Prefix(action.OriginalPath)))
            return $"Cannot restore: something already exists at {action.OriginalPath}.";

        if (action.Sha256AtAction is { Length: 32 })
        {
            var live = await FileHasher.ComputeSha256Async(action.QuarantinePath, ct);
            if (!live.SequenceEqual(action.Sha256AtAction))
                return "Cannot restore: the quarantined file no longer matches its recorded hash.";
        }

        Directory.CreateDirectory(LongPath.Prefix(Path.GetDirectoryName(action.OriginalPath)!));
        File.Move(LongPath.Prefix(action.QuarantinePath), LongPath.Prefix(action.OriginalPath), overwrite: false);

        action.RestoredUtc = DateTime.UtcNow;
        if (action.File is not null)
        {
            action.File.IsQuarantined = false;
            action.File.IsMissing = false;
        }

        db.Actions.Add(new ActionRecord
        {
            FileId = action.FileId,
            ActionType = ActionType.Restore,
            OriginalPath = action.OriginalPath,
            QuarantinePath = action.QuarantinePath,
            SizeBytes = action.SizeBytes,
            Sha256AtAction = action.Sha256AtAction,
            PerformedUtc = DateTime.UtcNow,
            Note = $"Restored from action {action.ActionId}"
        });

        return null;
    }

    public sealed record QuarantineBatch(
        string Folder, int PendingFiles, long PendingBytes, DateTime FirstUtc, DateTime LastUtc);

    /// <summary>Quarantine batches that still have files in them, newest first.</summary>
    public async Task<List<QuarantineBatch>> ListBatchesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var pending = await db.Actions.AsNoTracking()
            .Where(a => a.ActionType == ActionType.Quarantine
                     && a.RestoredUtc == null && a.PurgedUtc == null
                     && a.QuarantinePath != null)
            .Select(a => new { a.QuarantinePath, a.SizeBytes, a.PerformedUtc })
            .ToListAsync(ct);

        return pending
            .GroupBy(a => Path.GetDirectoryName(a.QuarantinePath!) ?? "")
            .Select(g => new QuarantineBatch(
                g.Key, g.Count(), g.Sum(x => x.SizeBytes),
                g.Min(x => x.PerformedUtc), g.Max(x => x.PerformedUtc)))
            .OrderByDescending(b => b.LastUtc)
            .ToList();
    }

    /// <summary>
    /// Puts everything back. The single most important escape hatch in the tool: a bulk approval
    /// can queue tens of thousands of files in one click, and undoing that one row at a time from
    /// the History table is not a realistic recovery path.
    ///
    /// Each file goes through the same checks as an individual restore - the original path must be
    /// free and the bytes must still match what was recorded - so a partial failure skips that file
    /// and reports it rather than aborting or overwriting anything.
    /// </summary>
    public async Task<(int Restored, int Skipped, List<string> Problems)> RestoreAllAsync(
        string? batchFolder = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var query = db.Actions
            .Where(a => a.ActionType == ActionType.Quarantine
                     && a.RestoredUtc == null && a.PurgedUtc == null);

        if (!string.IsNullOrEmpty(batchFolder))
            query = query.Where(a => a.QuarantinePath != null && a.QuarantinePath.StartsWith(batchFolder));

        var ids = await query.OrderBy(a => a.ActionId).Select(a => a.ActionId).ToListAsync(ct);

        var restored = 0;
        var problems = new List<string>();

        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var error = await RestoreCoreAsync(db, id, ct);
            if (error is null) restored++;
            else if (problems.Count < 100) problems.Add($"Action {id}: {error}");

            // Save in batches so a failure part-way through does not discard everything already
            // put back successfully.
            if (restored % 200 == 0) await db.SaveChangesAsync(ct);
        }

        await db.SaveChangesAsync(ct);

        logger.LogInformation("Restored {Restored} of {Total} quarantined file(s)", restored, ids.Count);
        return (restored, ids.Count - restored, problems);
    }

    /// <summary>Permanently removes quarantined files older than the retention window. Separate,
    /// explicit, and never invoked by the cleanup flow itself.</summary>
    public async Task<(int Purged, long Bytes)> PurgeAsync(TimeSpan olderThan, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var cutoff = DateTime.UtcNow - olderThan;
        var candidates = await db.Actions
            .Where(a => a.ActionType == ActionType.Quarantine
                     && a.RestoredUtc == null && a.PurgedUtc == null
                     && a.PerformedUtc < cutoff)
            .ToListAsync(ct);

        var purged = 0;
        long bytes = 0;

        foreach (var a in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (a.QuarantinePath is not null && File.Exists(LongPath.Prefix(a.QuarantinePath)))
                    File.Delete(LongPath.Prefix(a.QuarantinePath));
                a.PurgedUtc = DateTime.UtcNow;
                purged++;
                bytes += a.SizeBytes;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to purge {Path}", a.QuarantinePath);
            }
        }

        await db.SaveChangesAsync(ct);
        return (purged, bytes);
    }

    private string ResolveQuarantineRoot(IReadOnlyList<string> rootPaths)
    {
        var name = options.QuarantineFolderName;
        if (Path.IsPathRooted(name)) return name;
        if (rootPaths.Count == 0)
            throw new InvalidOperationException("No roots configured; cannot resolve the quarantine folder.");
        return Path.Combine(rootPaths[0], name);
    }

    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true };

    private sealed record ManifestEntry(
        long FileId, string OriginalPath, string QuarantinePath,
        long SizeBytes, string Sha256, DateTime QuarantinedUtc);
}
