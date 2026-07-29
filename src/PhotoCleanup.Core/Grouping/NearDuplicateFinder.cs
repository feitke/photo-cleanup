namespace PhotoCleanup.Core.Grouping;

public sealed record FingerprintEntry(long FileId, ulong[] Hash);

public sealed record NearCluster(long SeedFileId, IReadOnlyList<(long FileId, int Distance)> Members);

/// <summary>
/// Greedy seed-anchored clustering over perceptual fingerprints, used for both images and video.
///
/// Transitive (union-find) clustering was rejected on purpose: with a non-zero threshold, chains of
/// "A is near B, B is near C" merge visually unrelated media into one enormous blob. Anchoring on a
/// seed guarantees every member is within the threshold of that seed, which keeps groups tight and
/// actually reviewable.
/// </summary>
public static class NearDuplicateFinder
{
    /// <summary>Solid-colour frames hash to all-zero or all-ones. Black video intros and blank
    /// scans are not duplicates of each other in any useful sense, and would otherwise collapse
    /// into a single group of thousands.</summary>
    public static bool IsDegenerate(ulong[] hash) =>
        hash.Length == 0 || hash.All(h => h == 0UL) || hash.All(h => h == ulong.MaxValue);

    public static List<NearCluster> Cluster(
        IEnumerable<FingerprintEntry> entries, int threshold, int maxGroupSize = 500)
    {
        var list = entries.Where(e => !IsDegenerate(e.Hash)).OrderBy(e => e.FileId).ToList();
        if (list.Count < 2) return [];

        var tree = new BkTree();
        foreach (var e in list) tree.Add(e.Hash, e.FileId);

        var assigned = new HashSet<long>();
        var clusters = new List<NearCluster>();

        foreach (var seed in list)
        {
            if (!assigned.Add(seed.FileId)) continue;

            var hits = tree.Search(seed.Hash, threshold)
                           .Where(h => h.Id != seed.FileId && !assigned.Contains(h.Id))
                           .OrderBy(h => h.Distance)
                           .Take(maxGroupSize - 1)
                           .ToList();

            if (hits.Count == 0) continue;

            foreach (var (id, _) in hits) assigned.Add(id);

            var members = new List<(long, int)> { (seed.FileId, 0) };
            members.AddRange(hits.Select(h => (h.Id, h.Distance)));
            clusters.Add(new NearCluster(seed.FileId, members));
        }

        return clusters;
    }
}
