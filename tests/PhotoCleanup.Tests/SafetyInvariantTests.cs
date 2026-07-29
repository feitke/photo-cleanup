using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Safety;
using Xunit;

namespace PhotoCleanup.Tests;

/// <summary>
/// The rules in DeletePlanValidator are the reason this tool can be trusted with an irreplaceable
/// photo library. Each one gets an explicit test that proves it refuses the dangerous case.
/// </summary>
public class SafetyInvariantTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "pcroot");

    private static FileRecord File(long id, string name, byte[]? sha = null,
        bool placeholder = false, bool missing = false, bool quarantined = false) => new()
    {
        FileId = id,
        RootId = 1,
        RelativePath = name,
        FileName = Path.GetFileName(name),
        SizeBytes = 1000,
        Sha256 = sha ?? new byte[32],
        IsPlaceholder = placeholder,
        IsMissing = missing,
        IsQuarantined = quarantined,
        Root = new Root { RootId = 1, Path = Root }
    };

    private static DeletePlanItem Item(FileRecord f, long groupId = 1) =>
        new(f.FileId, groupId, Path.Combine(Root, f.RelativePath), f.RelativePath, f.SizeBytes, f.Sha256);

    private static PlanValidationResult Validate(
        IEnumerable<FileRecord> all, IEnumerable<long> removing, IEnumerable<long> keeping,
        GroupType type = GroupType.Exact)
    {
        var files = all.ToDictionary(f => f.FileId);
        var rm = removing.ToList();
        var keep = keeping.ToList();
        var group = new PlanGroup(1, type, rm.Concat(keep).ToList(), rm, keep);
        var plan = new DeletePlan(rm.Select(id => Item(files[id])).ToList(), [group], DateTime.UtcNow);
        return DeletePlanValidator.Validate(plan, files, [Root]);
    }

    [Fact]
    public void Rejects_plan_that_would_delete_every_member_of_a_group()
    {
        var a = File(1, "a.jpg");
        var b = File(2, "b.jpg");

        var result = Validate([a, b], removing: [1, 2], keeping: []);

        Assert.False(result.IsValid);
        Assert.Contains(result.Violations, v => v.Rule == "LastCopy");
    }

    [Fact]
    public void Accepts_plan_that_retains_one_member()
    {
        var a = File(1, "a.jpg");
        var b = File(2, "b.jpg");

        var result = Validate([a, b], removing: [2], keeping: [1]);

        Assert.True(result.IsValid, string.Join("; ", result.Violations.Select(v => v.Message)));
    }

    [Fact]
    public void Rejects_deletion_of_a_file_that_was_never_hashed()
    {
        var a = File(1, "a.jpg");
        var b = File(2, "b.jpg");
        b.Sha256 = null;

        var result = Validate([a, b], removing: [2], keeping: [1]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Violations, v => v.Rule == "Unhashed");
    }

    [Fact]
    public void Rejects_deletion_of_a_cloud_placeholder()
    {
        var a = File(1, "a.jpg");
        var b = File(2, "b.jpg", placeholder: true);

        var result = Validate([a, b], removing: [2], keeping: [1]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Violations, v => v.Rule == "Placeholder");
    }

    [Fact]
    public void Rejects_exact_group_deletion_when_no_survivor_shares_the_hash()
    {
        var a = File(1, "a.jpg", sha: Enumerable.Repeat((byte)1, 32).ToArray());
        var b = File(2, "b.jpg", sha: Enumerable.Repeat((byte)2, 32).ToArray());

        var result = Validate([a, b], removing: [2], keeping: [1]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Violations, v => v.Rule == "HashMismatch");
    }

    [Fact]
    public void Rejects_plan_whose_retained_file_is_missing_from_disk()
    {
        var a = File(1, "a.jpg", missing: true);
        var b = File(2, "b.jpg");

        var result = Validate([a, b], removing: [2], keeping: [1]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Violations, v => v.Rule == "KeeperMissing");
    }

    [Fact]
    public void Rejects_paths_outside_every_configured_root()
    {
        var a = File(1, "a.jpg");
        var b = File(2, "b.jpg");
        var files = new[] { a, b }.ToDictionary(f => f.FileId);

        var outsider = new DeletePlanItem(2, 1, Path.Combine(Path.GetTempPath(), "elsewhere", "b.jpg"),
            "b.jpg", 1000, b.Sha256);
        var group = new PlanGroup(1, GroupType.Exact, [1, 2], [2], [1]);
        var plan = new DeletePlan([outsider], [group], DateTime.UtcNow);

        var result = DeletePlanValidator.Validate(plan, files, [Root]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Violations, v => v.Rule == "OutsideRoot");
    }

    [Fact]
    public void Rejects_deleting_the_elected_keeper()
    {
        var a = File(1, "a.jpg");
        var b = File(2, "b.jpg");
        var files = new[] { a, b }.ToDictionary(f => f.FileId);

        // Malformed plan: file 1 is listed both as retained and as a deletion target.
        var group = new PlanGroup(1, GroupType.Exact, [1, 2], [1], [1]);
        var plan = new DeletePlan([Item(a)], [group], DateTime.UtcNow);

        var result = DeletePlanValidator.Validate(plan, files, [Root]);

        Assert.False(result.IsValid);
        Assert.Contains(result.Violations, v => v.Rule == "KeeperDeletion");
    }

    [Fact]
    public void ThrowIfInvalid_throws_and_names_every_broken_rule()
    {
        var a = File(1, "a.jpg");
        var b = File(2, "b.jpg");
        var result = Validate([a, b], removing: [1, 2], keeping: []);

        var ex = Assert.Throws<InvalidOperationException>(result.ThrowIfInvalid);
        Assert.Contains("LastCopy", ex.Message);
    }
}
