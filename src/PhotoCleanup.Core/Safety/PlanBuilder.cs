using Microsoft.EntityFrameworkCore;
using PhotoCleanup.Core.Data;

namespace PhotoCleanup.Core.Safety;

/// <summary>
/// Turns approved groups into a delete plan: every non-keeper member of every approved, unresolved
/// group. The plan is inert - building one moves nothing. It exists so the user sees exactly what
/// would happen, and so the validator has a concrete artefact to reject.
/// </summary>
public sealed class PlanBuilder(IDbContextFactory<PhotoCleanupDbContext> dbFactory)
{
    public async Task<DeletePlan> BuildAsync(IReadOnlyCollection<long>? groupIds = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.DupGroups
            .AsNoTracking()
            .Include(g => g.Members).ThenInclude(m => m.File).ThenInclude(f => f!.Root)
            .Where(g => g.ResolvedUtc == null && g.ApprovedUtc != null);

        if (groupIds is { Count: > 0 })
            query = query.Where(g => groupIds.Contains(g.GroupId));

        var groups = await query.ToListAsync(ct);

        var items = new List<DeletePlanItem>();
        var planGroups = new List<PlanGroup>();

        foreach (var g in groups)
        {
            var live = g.Members
                .Where(m => m.File is not null && !m.File.IsQuarantined && !m.File.IsMissing)
                .ToList();

            // A group that has already lost members to earlier cleanups may no longer have anything
            // to remove. Skip rather than emit a plan entry that the validator would reject.
            if (live.Count < 2) continue;

            var removing = live.Where(m => !m.IsKeeper).ToList();
            if (removing.Count == 0) continue;

            planGroups.Add(new PlanGroup(
                g.GroupId,
                g.GroupType,
                live.Select(m => m.FileId).ToList(),
                removing.Select(m => m.FileId).ToList(),
                live.Where(m => m.IsKeeper).Select(m => m.FileId).ToList()));

            foreach (var m in removing)
            {
                var f = m.File!;
                items.Add(new DeletePlanItem(
                    f.FileId, g.GroupId,
                    Path.Combine(f.Root!.Path, f.RelativePath),
                    f.RelativePath, f.SizeBytes, f.Sha256));
            }
        }

        return new DeletePlan(items, planGroups, DateTime.UtcNow);
    }

    /// <summary>Validates a plan against current database state without executing anything.</summary>
    public async Task<PlanValidationResult> ValidateAsync(DeletePlan plan, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var roots = await db.Roots.AsNoTracking().Select(r => r.Path).ToListAsync(ct);
        var ids = plan.Items.Select(i => i.FileId)
                            .Concat(plan.Groups.SelectMany(g => g.AllMemberFileIds))
                            .Distinct().ToList();

        var files = await db.Files.AsNoTracking()
            .Where(f => ids.Contains(f.FileId))
            .ToDictionaryAsync(f => f.FileId, ct);

        return DeletePlanValidator.Validate(plan, files, roots);
    }
}
