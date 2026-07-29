using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PhotoCleanup.Core.Data;

namespace PhotoCleanup.Core.Pipeline;

public sealed record RescanResetResult(
    int PerceptualHashesCleared, int MissingFlagsCleared, int GroupsRemoved, int ErrorsCleared);

/// <summary>
/// Bulk resets that put the catalogue back into a state where the next scan re-derives everything,
/// without dropping the database and losing quarantine history.
///
/// This exists because the alternative advice - "drop the database and start again" - throws away
/// the audit trail of every cleanup already performed, which is the one record that makes a
/// quarantined file recoverable.
/// </summary>
public sealed class CatalogueMaintenance(PhotoCleanupDbContext db, ILogger<CatalogueMaintenance> logger)
{
    /// <summary>
    /// Clears the state that makes a scan skip work, so the next run re-evaluates the whole library:
    ///
    ///   - perceptual fingerprints, so similarity is recomputed with the current algorithm
    ///   - the missing flag, so rows excluded by an earlier run are considered again
    ///   - stale scan errors
    ///   - unresolved similarity groups, which the next scan rebuilds
    ///
    /// SHA-256 values are deliberately kept: they describe file content, which has not changed, and
    /// re-reading every byte of a multi-terabyte library to recompute them would cost hours for no
    /// benefit. Quarantined rows are left completely untouched - they are history.
    /// </summary>
    public async Task<RescanResetResult> PrepareFullRescanAsync(CancellationToken ct = default)
    {
        var hashes = await db.Files
            .Where(f => !f.IsQuarantined && (f.PHash != null || f.VideoFingerprint != null))
            .ExecuteUpdateAsync(s => s
                .SetProperty(f => f.PHash, (byte[]?)null)
                .SetProperty(f => f.VideoFingerprint, (byte[]?)null), ct);

        var missing = await db.Files
            .Where(f => f.IsMissing && !f.IsQuarantined)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.IsMissing, false), ct);

        var errors = await db.Files
            .Where(f => f.ScanError != null && !f.IsQuarantined)
            .ExecuteUpdateAsync(s => s
                .SetProperty(f => f.ScanError, (string?)null)
                .SetProperty(f => f.ScanState, ScanState.Enumerated), ct);

        // Only unresolved similarity groups. Exact groups are cheap to rebuild too, but resolved
        // groups of any type record a decision the user already made and are never touched.
        var groupIds = await db.DupGroups
            .Where(g => g.ResolvedUtc == null)
            .Select(g => g.GroupId)
            .ToListAsync(ct);

        await db.DupMembers.Where(m => groupIds.Contains(m.GroupId)).ExecuteDeleteAsync(ct);
        var groups = await db.DupGroups.Where(g => groupIds.Contains(g.GroupId)).ExecuteDeleteAsync(ct);

        logger.LogInformation(
            "Full rescan prepared: {Hashes} fingerprint(s) cleared, {Missing} missing flag(s) cleared, " +
            "{Groups} unresolved group(s) removed", hashes, missing, groups);

        return new RescanResetResult(hashes, missing, groups, errors);
    }

    /// <summary>
    /// Removes catalogue rows belonging to folders that are no longer configured, so their files
    /// stop contributing to every total. Rows referenced by an action are kept: they are the record
    /// of something that was moved, and deleting them would orphan the ability to restore it.
    /// </summary>
    public async Task<(int RootsRemoved, int FilesRemoved)> ForgetUnconfiguredRootsAsync(
        IReadOnlyCollection<string> configuredRoots, CancellationToken ct = default)
    {
        var configured = configuredRoots.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var stale = await db.Roots.Where(r => !configured.Contains(r.Path)).Select(r => r.RootId).ToListAsync(ct);
        if (stale.Count == 0) return (0, 0);

        var removable = db.Files.Where(f => stale.Contains(f.RootId)
                                         && !f.IsQuarantined
                                         && !db.Actions.Any(a => a.FileId == f.FileId));

        var fileIds = await removable.Select(f => f.FileId).ToListAsync(ct);
        await db.DupMembers.Where(m => fileIds.Contains(m.FileId)).ExecuteDeleteAsync(ct);
        await db.ImageMeta.Where(m => fileIds.Contains(m.FileId)).ExecuteDeleteAsync(ct);
        await db.VideoMeta.Where(m => fileIds.Contains(m.FileId)).ExecuteDeleteAsync(ct);
        var files = await db.Files.Where(f => fileIds.Contains(f.FileId)).ExecuteDeleteAsync(ct);

        // Only drop the root itself once nothing references it any more.
        var emptyRoots = await db.Roots
            .Where(r => stale.Contains(r.RootId) && !db.Files.Any(f => f.RootId == r.RootId))
            .ExecuteDeleteAsync(ct);

        logger.LogInformation("Forgot {Roots} unconfigured root(s), removing {Files} file row(s)",
            emptyRoots, files);

        return (emptyRoots, files);
    }
}
