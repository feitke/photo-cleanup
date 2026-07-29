using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Options;
using PhotoCleanup.Core.Safety;
using PhotoCleanup.Core.Video;

namespace PhotoCleanup.Core.Grouping;

/// <summary>
/// Turns hashes into reviewable duplicate groups and elects a keeper for each.
///
/// Groups are rebuilt from scratch on every run, but only groups the user has not yet resolved.
/// Resolved groups are historical records of a decision and are never touched again.
/// </summary>
public sealed class GroupBuilder(
    PhotoCleanupDbContext db,
    PhotoCleanupOptions options,
    ILogger<GroupBuilder> logger)
{
    /// <summary>Byte-identical files. The only group type where bulk approval is reasonable,
    /// because the members are provably interchangeable.</summary>
    public async Task<int> BuildExactGroupsAsync(CancellationToken ct = default)
    {
        await ClearUnresolvedAsync(GroupType.Exact, ct);

        var candidates = await LoadCandidatesAsync(f => f.Sha256 != null, ct);

        var groups = candidates
            .Where(f => f.Sha256 is { Length: 32 })
            .GroupBy(f => Convert.ToHexString(f.Sha256!))
            .Where(g => g.Count() > 1)
            .ToList();

        var created = 0;
        foreach (var chunk in groups.Chunk(500))
        {
            foreach (var g in chunk)
                CreateGroup(GroupType.Exact, g.Key[..16], g.ToList(), _ => 0);

            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            created += chunk.Length;
        }

        logger.LogInformation("Built {Count} exact duplicate group(s)", created);
        return created;
    }

    /// <summary>Visually similar stills: resized exports, re-compressed shares, light edits.</summary>
    public async Task<int> BuildNearGroupsAsync(CancellationToken ct = default)
    {
        await ClearUnresolvedAsync(GroupType.Near, ct);

        var candidates = await LoadCandidatesAsync(f => f.IsImage && f.PHash != null, ct);
        var byId = candidates.ToDictionary(f => f.FileId);

        var entries = candidates
            .Where(f => f.PHash is { Length: Hashing.PerceptualHash.Bytes })
            .Select(f => new FingerprintEntry(f.FileId, Hashing.PerceptualHash.FromBytes(f.PHash!)));

        var clusters = NearDuplicateFinder.Cluster(
            entries, options.NearDuplicateThreshold, options.MaxNearGroupSize);

        var created = await PersistClustersAsync(clusters, byId, GroupType.Near, ct);
        logger.LogInformation("Built {Count} near-duplicate image group(s)", created);
        return created;
    }

    /// <summary>Visually similar video: re-encodes, downscaled exports, container conversions.</summary>
    public async Task<int> BuildNearVideoGroupsAsync(CancellationToken ct = default)
    {
        await ClearUnresolvedAsync(GroupType.NearVideo, ct);

        var candidates = await LoadCandidatesAsync(f => f.IsVideo && f.VideoFingerprint != null, ct);
        var byId = candidates.ToDictionary(f => f.FileId);

        var entries = candidates
            .Where(f => f.VideoFingerprint is { Length: >= Hashing.PerceptualHash.Bytes })
            .Select(f => new FingerprintEntry(f.FileId, VideoFingerprinter.FromBytes(f.VideoFingerprint!)))
            .ToList();

        // Fingerprints of differing lengths are not comparable, so cluster each width separately.
        // In practice everything shares VideoFrameSamples, but a settings change mid-library
        // would otherwise produce nonsense distances.
        var clusters = new List<NearCluster>();
        foreach (var byWidth in entries.GroupBy(e => e.Hash.Length))
            clusters.AddRange(NearDuplicateFinder.Cluster(
                byWidth, options.VideoNearDuplicateThreshold, options.MaxNearGroupSize));

        var created = await PersistClustersAsync(clusters, byId, GroupType.NearVideo, ct);
        logger.LogInformation("Built {Count} near-duplicate video group(s)", created);
        return created;
    }

    /// <summary>
    /// Files whose names normalise to the same key but whose content differs. The lowest-confidence
    /// queue by far: "IMG_1234.jpg" and "IMG_1234 (1).jpg" with different hashes are genuinely
    /// different pictures, so these are surfaced for eyeballing and never auto-selected.
    /// </summary>
    public async Task<int> BuildNameGroupsAsync(CancellationToken ct = default)
    {
        await ClearUnresolvedAsync(GroupType.Name, ct);

        // Anything already caught as an exact duplicate does not need a second, weaker group.
        var alreadyExact = await db.DupMembers
            .Where(m => m.Group!.GroupType == GroupType.Exact && m.Group.ResolvedUtc == null)
            .Select(m => m.FileId)
            .ToListAsync(ct);
        var exactSet = alreadyExact.ToHashSet();

        var candidates = await LoadCandidatesAsync(f => f.NameKey != "", ct);

        var groups = candidates
            .Where(f => !exactSet.Contains(f.FileId))
            .GroupBy(f => f.NameKey)
            .Where(g => g.Count() > 1)
            // Same name AND same content is an exact duplicate, handled elsewhere; what is
            // interesting here is same name, different content.
            .Where(g => g.Select(f => f.Sha256 is null ? "?" : Convert.ToHexString(f.Sha256)).Distinct().Count() > 1)
            .ToList();

        var created = 0;
        foreach (var chunk in groups.Chunk(500))
        {
            foreach (var g in chunk)
                CreateGroup(GroupType.Name, g.Key, g.ToList(), _ => 0);

            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            created += chunk.Length;
        }

        logger.LogInformation("Built {Count} name-similarity group(s)", created);
        return created;
    }

    // ---- helpers ---------------------------------------------------------------------------

    private async Task<List<FileRecord>> LoadCandidatesAsync(
        System.Linq.Expressions.Expression<Func<FileRecord, bool>> predicate, CancellationToken ct)
        => await db.Files
            .AsNoTracking()
            .Include(f => f.ImageMeta)
            .Include(f => f.VideoMeta)
            .Where(f => !f.IsQuarantined && !f.IsMissing)
            .Where(predicate)
            .ToListAsync(ct);

    private async Task<int> PersistClustersAsync(
        List<NearCluster> clusters, Dictionary<long, FileRecord> byId, GroupType type, CancellationToken ct)
    {
        var created = 0;
        foreach (var chunk in clusters.Chunk(500))
        {
            foreach (var cluster in chunk)
            {
                var members = cluster.Members
                    .Where(m => byId.ContainsKey(m.FileId))
                    .Select(m => byId[m.FileId])
                    .ToList();

                if (members.Count < 2) continue;

                var distances = cluster.Members.ToDictionary(m => m.FileId, m => m.Distance);
                CreateGroup(type, $"seed:{cluster.SeedFileId}", members,
                            id => (byte)Math.Min(255, distances.GetValueOrDefault(id)));
                created++;
            }

            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        return created;
    }

    private void CreateGroup(GroupType type, string key, List<FileRecord> members, Func<long, byte> distance)
    {
        var candidates = members.Select(KeeperCandidate.From).ToList();
        var keeper = KeeperElection.Elect(candidates, type);

        var group = new DupGroup
        {
            GroupType = type,
            GroupKey = key.Length > 200 ? key[..200] : key,
            MemberCount = members.Count,
            WastedBytes = members.Where(m => m.FileId != keeper.FileId).Sum(m => m.SizeBytes),
            CreatedUtc = DateTime.UtcNow
        };

        foreach (var m in members)
            group.Members.Add(new DupMember
            {
                FileId = m.FileId,
                IsKeeper = m.FileId == keeper.FileId,
                Distance = distance(m.FileId),
                KeeperReason = m.FileId == keeper.FileId ? Truncate(keeper.Reason, 200) : null
            });

        db.DupGroups.Add(group);
    }

    private async Task ClearUnresolvedAsync(GroupType type, CancellationToken ct)
    {
        // Resolved groups are the audit trail of a decision the user already made. Only pending
        // groups are discarded and rebuilt.
        await db.DupGroups
            .Where(g => g.GroupType == type && g.ResolvedUtc == null)
            .ExecuteDeleteAsync(ct);
        db.ChangeTracker.Clear();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
