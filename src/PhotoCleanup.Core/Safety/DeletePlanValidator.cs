using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Util;

namespace PhotoCleanup.Core.Safety;

/// <summary>
/// The last line of defence. Every rule here is a reason to refuse a deletion, and the whole plan is
/// rejected if any single item fails - there is no partial execution.
///
/// This lives in Core, not in the UI, so no code path can reach the file system without passing
/// through it. Rule 1 (never empty a group) is the invariant the entire tool exists to protect.
/// </summary>
public static class DeletePlanValidator
{
    public static PlanValidationResult Validate(
        DeletePlan plan,
        IReadOnlyDictionary<long, FileRecord> filesById,
        IReadOnlyCollection<string> allowedRoots)
    {
        var v = new List<PlanViolation>();

        if (plan.Items.Count == 0)
            v.Add(new PlanViolation(null, null, "EmptyPlan", "The plan contains no files."));

        var removing = plan.Items.Select(i => i.FileId).ToHashSet();

        if (removing.Count != plan.Items.Count)
            v.Add(new PlanViolation(null, null, "DuplicateItem",
                "The same file appears more than once in the plan."));

        // ---- Group-level rules -------------------------------------------------------------
        foreach (var g in plan.Groups)
        {
            var survivors = g.AllMemberFileIds.Where(id => !removing.Contains(id)).ToList();

            // RULE 1 - LAST COPY. A group must never be emptied.
            if (survivors.Count == 0)
                v.Add(new PlanViolation(null, g.GroupId, "LastCopy",
                    $"Group {g.GroupId} would lose every one of its {g.AllMemberFileIds.Count} members. " +
                    "At least one file must always be retained."));

            // RULE 2 - the survivor must actually still exist and be verifiable.
            foreach (var id in survivors)
            {
                if (!filesById.TryGetValue(id, out var keeper))
                {
                    v.Add(new PlanViolation(id, g.GroupId, "UnknownKeeper",
                        $"Retained file {id} is not present in the database snapshot."));
                    continue;
                }

                if (keeper.IsMissing)
                    v.Add(new PlanViolation(id, g.GroupId, "KeeperMissing",
                        $"Retained file '{keeper.RelativePath}' is flagged missing from disk."));

                if (keeper.IsQuarantined)
                    v.Add(new PlanViolation(id, g.GroupId, "KeeperQuarantined",
                        $"Retained file '{keeper.RelativePath}' is already in quarantine."));
            }

            // RULE 3 - for exact groups every removal must be byte-identical to a survivor.
            if (g.GroupType == GroupType.Exact)
            {
                var survivorHashes = survivors
                    .Where(filesById.ContainsKey)
                    .Select(id => filesById[id].Sha256)
                    .Where(h => h is { Length: 32 })
                    .Select(h => Convert.ToHexString(h!))
                    .ToHashSet();

                foreach (var id in g.RemovingFileIds)
                {
                    if (!filesById.TryGetValue(id, out var f) || f.Sha256 is not { Length: 32 }) continue;
                    if (!survivorHashes.Contains(Convert.ToHexString(f.Sha256)))
                        v.Add(new PlanViolation(id, g.GroupId, "HashMismatch",
                            $"'{f.RelativePath}' is queued for deletion from an exact group but no " +
                            "retained member shares its SHA-256."));
                }
            }
        }

        var groupIds = plan.Groups.Select(g => g.GroupId).ToHashSet();

        // ---- Item-level rules --------------------------------------------------------------
        foreach (var item in plan.Items)
        {
            if (!groupIds.Contains(item.GroupId))
            {
                v.Add(new PlanViolation(item.FileId, item.GroupId, "OrphanItem",
                    $"File {item.FileId} is queued for deletion but its group is not in the plan."));
                continue;
            }

            if (!filesById.TryGetValue(item.FileId, out var f))
            {
                v.Add(new PlanViolation(item.FileId, item.GroupId, "UnknownFile",
                    $"File {item.FileId} is not present in the database snapshot."));
                continue;
            }

            // RULE 4 - never delete something that was never verified.
            if (f.Sha256 is not { Length: 32 })
                v.Add(new PlanViolation(item.FileId, item.GroupId, "Unhashed",
                    $"'{f.RelativePath}' has no SHA-256. Unverified files are never deleted."));

            // RULE 5 - never delete a cloud placeholder. Its content was never inspected.
            if (f.IsPlaceholder)
                v.Add(new PlanViolation(item.FileId, item.GroupId, "Placeholder",
                    $"'{f.RelativePath}' is a cloud-only placeholder and was never read."));

            if (f.IsQuarantined)
                v.Add(new PlanViolation(item.FileId, item.GroupId, "AlreadyQuarantined",
                    $"'{f.RelativePath}' is already in quarantine."));

            // RULE 6 - never touch anything outside a configured root.
            if (!IsUnderAnyRoot(item.FullPath, allowedRoots))
                v.Add(new PlanViolation(item.FileId, item.GroupId, "OutsideRoot",
                    $"'{item.FullPath}' is outside every configured root."));

            // RULE 7 - the keeper flag is authoritative; a keeper is never a deletion target.
            if (plan.Groups.First(g => g.GroupId == item.GroupId).RetainingFileIds.Contains(item.FileId))
                v.Add(new PlanViolation(item.FileId, item.GroupId, "KeeperDeletion",
                    $"'{f.RelativePath}' is marked as the keeper for its group."));
        }

        return new PlanValidationResult(v);
    }

    public static bool IsUnderAnyRoot(string fullPath, IReadOnlyCollection<string> roots)
    {
        var normalized = Normalize(fullPath);
        foreach (var root in roots)
        {
            var r = Normalize(root);
            if (!r.EndsWith(Path.DirectorySeparatorChar)) r += Path.DirectorySeparatorChar;
            if (normalized.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string Normalize(string p)
    {
        p = p.Replace('/', Path.DirectorySeparatorChar);
        try { p = Path.GetFullPath(p); } catch { /* keep the raw form */ }
        return p;
    }
}
