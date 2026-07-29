using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Grouping;

namespace PhotoCleanup.Core.Safety;

public sealed record KeeperResult(long FileId, string Reason);

/// <summary>
/// Picks which member of a duplicate group is the original. Deterministic, and always accompanied by
/// a human-readable reason so the choice can be audited and overridden in the UI rather than trusted
/// blindly.
///
/// The rules differ by group type on purpose:
///   Exact groups are byte-identical, so resolution and file size carry no information. Only
///   provenance does - the oldest, shallowest, least "copy-looking" path wins.
///
///   Near groups are NOT identical. They typically pair an original against a resized export or a
///   re-compressed share copy, so the highest-resolution, largest file wins - discarding the
///   original in favour of a downscale would be a silent quality loss.
/// </summary>
public static class KeeperElection
{
    public static KeeperResult Elect(IReadOnlyList<KeeperCandidate> candidates, GroupType groupType)
    {
        ArgumentOutOfRangeException.ThrowIfZero(candidates.Count);
        if (candidates.Count == 1) return new KeeperResult(candidates[0].FileId, "Only member");

        // A file that could not be hashed can never be deleted, so it must never be the sole
        // fallback keeper either. Prefer verifiable candidates when any exist.
        var pool = candidates.Where(c => c.HasSha256 && !c.IsPlaceholder).ToList();
        if (pool.Count == 0) pool = candidates.ToList();

        return groupType is GroupType.Near or GroupType.NearVideo
            ? ElectByQuality(pool)
            : ElectByProvenance(pool);
    }

    private static KeeperResult ElectByQuality(List<KeeperCandidate> pool)
    {
        var best = pool
            .OrderByDescending(c => c.PixelCount)          // 1. most pixels per frame
            .ThenByDescending(c => c.DurationSeconds)      // 2. full clip, not a trimmed copy
            .ThenByDescending(c => c.SizeBytes)            // 3. least re-compressed
            .ThenBy(c => c.DateTakenUtc ?? DateTime.MaxValue)
            .ThenBy(c => c.CreatedUtc)
            .ThenBy(c => c.FileId)
            .First();

        string reason;
        if (best.PixelCount > 0 && pool.Any(c => c.PixelCount != best.PixelCount))
            reason = $"Highest resolution in group ({best.PixelCount:N0} px)";
        else if (best.DurationSeconds > 0 && pool.Any(c => Math.Abs(c.DurationSeconds - best.DurationSeconds) > 0.5))
            reason = $"Longest runtime in group ({best.DurationSeconds:0.#}s)";
        else
            reason = $"Largest file in group ({best.SizeBytes:N0} bytes)";

        return new KeeperResult(best.FileId, reason);
    }

    private static KeeperResult ElectByProvenance(List<KeeperCandidate> pool)
    {
        var best = pool
            .OrderBy(c => c.DateTakenUtc ?? DateTime.MaxValue)   // 1. oldest capture date
            .ThenBy(c => c.CreatedUtc)                            // 2. oldest on disk
            .ThenBy(c => Depth(c.RelativePath))                   // 3. shallowest location
            .ThenBy(c => LooksLikeCopy(c.FileName) ? 1 : 0)       // 4. name without a copy suffix
            .ThenBy(c => c.FileName.Length)                       // 5. shortest name
            .ThenBy(c => c.FileId)                                // 6. deterministic tiebreak
            .First();

        string reason;
        if (best.DateTakenUtc.HasValue && pool.Any(c => c.DateTakenUtc != best.DateTakenUtc))
            reason = $"Oldest capture date ({best.DateTakenUtc:yyyy-MM-dd})";
        else if (pool.Any(c => c.CreatedUtc != best.CreatedUtc))
            reason = $"Oldest file on disk ({best.CreatedUtc:yyyy-MM-dd})";
        else if (pool.Any(c => Depth(c.RelativePath) != Depth(best.RelativePath)))
            reason = "Shallowest folder location";
        else if (!LooksLikeCopy(best.FileName) && pool.Any(c => LooksLikeCopy(c.FileName)))
            reason = "Filename has no copy suffix";
        else
            reason = "Shortest filename";

        return new KeeperResult(best.FileId, reason);
    }

    private static int Depth(string relativePath) =>
        relativePath.Count(ch => ch is '\\' or '/');

    /// <summary>True when normalising the name actually removed something, i.e. it carries a
    /// "(1)" / "- Copy" style suffix.</summary>
    public static bool LooksLikeCopy(string fileName) =>
        !string.Equals(
            NameNormalizer.ToKey(fileName),
            Path.GetFileNameWithoutExtension(fileName).Trim().ToLowerInvariant(),
            StringComparison.Ordinal);
}
