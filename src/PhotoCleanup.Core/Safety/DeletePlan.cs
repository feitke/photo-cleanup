using PhotoCleanup.Core.Data;

namespace PhotoCleanup.Core.Safety;

public sealed record DeletePlanItem(
    long FileId,
    long GroupId,
    string FullPath,
    string RelativePath,
    long SizeBytes,
    byte[]? Sha256);

/// <summary>A group as the plan understands it: every member, and which of them are marked for removal.</summary>
public sealed record PlanGroup(
    long GroupId,
    GroupType GroupType,
    IReadOnlyList<long> AllMemberFileIds,
    IReadOnlyList<long> RemovingFileIds,
    IReadOnlyList<long> RetainingFileIds);

public sealed record DeletePlan(
    IReadOnlyList<DeletePlanItem> Items,
    IReadOnlyList<PlanGroup> Groups,
    DateTime CreatedUtc)
{
    public long TotalBytes => Items.Sum(i => i.SizeBytes);
    public int FileCount => Items.Count;
    public int GroupCount => Groups.Count;
}

public sealed record PlanViolation(long? FileId, long? GroupId, string Rule, string Message);

public sealed record PlanValidationResult(IReadOnlyList<PlanViolation> Violations)
{
    public bool IsValid => Violations.Count == 0;

    public void ThrowIfInvalid()
    {
        if (IsValid) return;
        var detail = string.Join("\n", Violations.Select(v => $"  [{v.Rule}] {v.Message}"));
        throw new InvalidOperationException(
            $"Delete plan rejected by safety validator ({Violations.Count} violation(s)):\n{detail}");
    }
}
