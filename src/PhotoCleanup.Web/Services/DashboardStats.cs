using Microsoft.EntityFrameworkCore;
using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Options;

namespace PhotoCleanup.Web.Services;

public sealed record LibraryStats(
    long TotalFiles, long TotalBytes,
    long Images, long Videos,
    long Placeholders, long PlaceholderBytes,
    long Hashed, long Errors, long Quarantined,
    long ExactGroups, long ExactWaste,
    long NearGroups, long NearWaste,
    long NearVideoGroups, long NearVideoWaste,
    long NameGroups,
    long ApprovedGroups, long ApprovedWaste,
    IReadOnlyList<string> StaleRoots,
    long UnhashedGroupMembers);

public sealed class DashboardStats(IDbContextFactory<PhotoCleanupDbContext> dbFactory, PhotoCleanupOptions options)
{
    public async Task<LibraryStats> LoadAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var files = db.Files.AsNoTracking().Where(f => !f.IsMissing);

        var groups = db.DupGroups.AsNoTracking().Where(g => g.ResolvedUtc == null);

        async Task<(long Count, long Waste)> GroupStats(GroupType t)
        {
            var q = groups.Where(g => g.GroupType == t);
            return (await q.CountAsync(ct), await q.SumAsync(g => (long?)g.WastedBytes, ct) ?? 0);
        }

        var (exact, exactWaste) = await GroupStats(GroupType.Exact);
        var (near, nearWaste) = await GroupStats(GroupType.Near);
        var (nearVideo, nearVideoWaste) = await GroupStats(GroupType.NearVideo);
        var (name, _) = await GroupStats(GroupType.Name);

        var approved = groups.Where(g => g.ApprovedUtc != null);

        return new LibraryStats(
            await files.CountAsync(ct),
            await files.SumAsync(f => (long?)f.SizeBytes, ct) ?? 0,
            await files.CountAsync(f => f.IsImage, ct),
            await files.CountAsync(f => f.IsVideo, ct),
            await files.CountAsync(f => f.IsPlaceholder, ct),
            await files.Where(f => f.IsPlaceholder).SumAsync(f => (long?)f.SizeBytes, ct) ?? 0,
            await files.CountAsync(f => f.Sha256 != null, ct),
            await files.CountAsync(f => f.ScanState == ScanState.Error, ct),
            await db.Files.AsNoTracking().CountAsync(f => f.IsQuarantined, ct),
            exact, exactWaste, near, nearWaste, nearVideo, nearVideoWaste, name,
            await approved.CountAsync(ct),
            await approved.SumAsync(g => (long?)g.WastedBytes, ct) ?? 0,
            await StaleRootsAsync(db, ct),
            // Group members that cannot be acted on until they have been read in full.
            await db.Files.AsNoTracking()
                .Where(f => f.Sha256 == null && !f.IsPlaceholder && !f.IsMissing)
                .CountAsync(f => db.DupMembers.Any(m => m.FileId == f.FileId
                                                     && m.Group!.ResolvedUtc == null), ct));
    }

    /// <summary>Folders still contributing rows to the totals but no longer listed in configuration.
    /// Without this, changing Roots silently leaves the old library folded into every number.</summary>
    private async Task<IReadOnlyList<string>> StaleRootsAsync(PhotoCleanupDbContext db, CancellationToken ct)
    {
        var configured = options.Roots.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = await db.Roots.AsNoTracking().Select(r => r.Path).ToListAsync(ct);
        return known.Where(p => !configured.Contains(p)).ToList();
    }
}
