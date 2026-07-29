using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Options;
using PhotoCleanup.Core.Safety;
using Xunit;

namespace PhotoCleanup.Tests;

/// <summary>
/// End-to-end exercise of the cleanup flow against a real filesystem: files are actually moved,
/// actually restored, and the last-copy invariant is actually enforced at the point of no return.
/// SQLite in memory stands in for SQL Server, since QuarantineService touches only EF operations.
/// </summary>
public sealed class QuarantineFlowTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<PhotoCleanupDbContext> _dbOptions;
    private readonly string _root;
    private readonly PhotoCleanupOptions _options;

    public QuarantineFlowTests()
    {
        _connection = new SqliteConnection("Filename=:memory:");
        _connection.Open();
        _dbOptions = new DbContextOptionsBuilder<PhotoCleanupDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId
                .AmbientTransactionWarning))
            .Options;

        using (var db = NewDb()) db.Database.EnsureCreated();

        _root = Path.Combine(Path.GetTempPath(), "pc_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);

        _options = new PhotoCleanupOptions
        {
            Roots = [_root],
            QuarantineFolderName = ".photocleanup-quarantine"
        };
    }

    private PhotoCleanupDbContext NewDb() => new(_dbOptions);

    /// <summary>Hands out contexts over the same in-memory SQLite connection, mirroring how the
    /// app supplies a factory rather than a scoped context.</summary>
    private sealed class TestDbContextFactory(DbContextOptions<PhotoCleanupDbContext> options)
        : IDbContextFactory<PhotoCleanupDbContext>
    {
        public PhotoCleanupDbContext CreateDbContext() => new(options);
    }

    private IDbContextFactory<PhotoCleanupDbContext> Factory => new TestDbContextFactory(_dbOptions);

    private QuarantineService NewService(PhotoCleanupDbContext _ = null!) =>
        new(Factory, _options, NullLogger<QuarantineService>.Instance);

    /// <summary>Writes a real file and registers it, returning the tracked entity.</summary>
    private async Task<FileRecord> AddFileAsync(PhotoCleanupDbContext db, int rootId, string name, string content)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);

        var sha = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(path));
        var record = new FileRecord
        {
            RootId = rootId,
            RelativePath = name,
            FileName = Path.GetFileName(name),
            Extension = Path.GetExtension(name),
            NameKey = Path.GetFileNameWithoutExtension(name).ToLowerInvariant(),
            PathHash = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(name.ToLowerInvariant())),
            SizeBytes = new FileInfo(path).Length,
            CreatedUtc = DateTime.UtcNow,
            ModifiedUtc = DateTime.UtcNow,
            LastSeenUtc = DateTime.UtcNow,
            Sha256 = sha,
            ScanState = ScanState.Hashed
        };
        db.Files.Add(record);
        return record;
    }

    private async Task<(Root Root, FileRecord A, FileRecord B, DupGroup Group)> SeedDuplicatePairAsync()
    {
        await using var db = NewDb();
        var root = new Root { Path = _root, AddedUtc = DateTime.UtcNow };
        db.Roots.Add(root);
        await db.SaveChangesAsync();

        var a = await AddFileAsync(db, root.RootId, "original.jpg", "identical content");
        var b = await AddFileAsync(db, root.RootId, Path.Combine("sub", "copy.jpg"), "identical content");
        await db.SaveChangesAsync();

        var group = new DupGroup
        {
            GroupType = GroupType.Exact,
            MemberCount = 2,
            WastedBytes = b.SizeBytes,
            CreatedUtc = DateTime.UtcNow,
            ApprovedUtc = DateTime.UtcNow
        };
        group.Members.Add(new DupMember { FileId = a.FileId, IsKeeper = true, KeeperReason = "Test keeper" });
        group.Members.Add(new DupMember { FileId = b.FileId, IsKeeper = false });
        db.DupGroups.Add(group);
        await db.SaveChangesAsync();

        return (root, a, b, group);
    }

    [Fact]
    public async Task Quarantine_moves_the_duplicate_and_leaves_the_keeper_untouched()
    {
        var (_, a, b, _) = await SeedDuplicatePairAsync();

        await using var db = NewDb();
        var plan = await new PlanBuilder(Factory).BuildAsync();
        var outcome = await NewService(db).ExecuteAsync(plan);

        Assert.Equal(1, outcome.Moved);
        Assert.True(File.Exists(Path.Combine(_root, a.RelativePath)), "The keeper must still be in place.");
        Assert.False(File.Exists(Path.Combine(_root, b.RelativePath)), "The duplicate should have moved.");

        // Nothing is destroyed: the file is sitting in quarantine, byte-for-byte.
        var quarantined = Directory.GetFiles(Path.Combine(_root, ".photocleanup-quarantine"),
            "*copy.jpg", SearchOption.AllDirectories);
        var moved = Assert.Single(quarantined);
        Assert.Equal("identical content", await File.ReadAllTextAsync(moved));
    }

    [Fact]
    public async Task Quarantine_writes_a_manifest_recording_origin_and_hash()
    {
        await SeedDuplicatePairAsync();

        await using var db = NewDb();
        var plan = await new PlanBuilder(Factory).BuildAsync();
        await NewService(db).ExecuteAsync(plan);

        var manifest = Directory.GetFiles(Path.Combine(_root, ".photocleanup-quarantine"),
            "manifest.json", SearchOption.AllDirectories).Single();

        var json = await File.ReadAllTextAsync(manifest);
        Assert.Contains("OriginalPath", json);
        Assert.Contains("Sha256", json);
        Assert.Contains("copy.jpg", json);
    }

    [Fact]
    public async Task Restore_puts_the_file_back_exactly_where_it_came_from()
    {
        var (_, _, b, _) = await SeedDuplicatePairAsync();
        var originalPath = Path.Combine(_root, b.RelativePath);

        await using var db = NewDb();
        var service = NewService(db);
        await service.ExecuteAsync(await new PlanBuilder(Factory).BuildAsync());
        Assert.False(File.Exists(originalPath));

        var action = await db.Actions.FirstAsync(x => x.ActionType == ActionType.Quarantine);
        var error = await service.RestoreAsync(action.ActionId);

        Assert.Null(error);
        Assert.True(File.Exists(originalPath));
        Assert.Equal("identical content", await File.ReadAllTextAsync(originalPath));
    }

    [Fact]
    public async Task Restore_refuses_when_something_already_occupies_the_original_path()
    {
        var (_, _, b, _) = await SeedDuplicatePairAsync();

        await using var db = NewDb();
        var service = NewService(db);
        await service.ExecuteAsync(await new PlanBuilder(Factory).BuildAsync());

        // Something else has since taken the name. Overwriting it would destroy data.
        await File.WriteAllTextAsync(Path.Combine(_root, b.RelativePath), "a different file");

        var action = await db.Actions.FirstAsync(x => x.ActionType == ActionType.Quarantine);
        var error = await service.RestoreAsync(action.ActionId);

        Assert.NotNull(error);
        Assert.Contains("already exists", error);
    }

    [Fact]
    public async Task Execution_refuses_a_plan_that_would_empty_a_group()
    {
        var (_, a, b, group) = await SeedDuplicatePairAsync();

        await using var db = NewDb();

        // Hand-craft the dangerous plan the UI could never produce, and confirm Core still refuses.
        var files = await db.Files.Include(f => f.Root).ToDictionaryAsync(f => f.FileId);
        var items = new List<DeletePlanItem>
        {
            new(a.FileId, group.GroupId, Path.Combine(_root, a.RelativePath), a.RelativePath, a.SizeBytes, a.Sha256),
            new(b.FileId, group.GroupId, Path.Combine(_root, b.RelativePath), b.RelativePath, b.SizeBytes, b.Sha256)
        };
        var planGroup = new PlanGroup(group.GroupId, GroupType.Exact,
            [a.FileId, b.FileId], [a.FileId, b.FileId], []);
        var plan = new DeletePlan(items, [planGroup], DateTime.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(db).ExecuteAsync(plan));

        // The decisive assertion: both files are still on disk.
        Assert.True(File.Exists(Path.Combine(_root, a.RelativePath)));
        Assert.True(File.Exists(Path.Combine(_root, b.RelativePath)));
    }

    [Fact]
    public async Task Execution_skips_a_file_whose_content_changed_since_the_scan()
    {
        var (_, _, b, _) = await SeedDuplicatePairAsync();

        await using var db = NewDb();
        var plan = await new PlanBuilder(Factory).BuildAsync();

        // Verify-then-move: the file was edited between planning and execution.
        await File.WriteAllTextAsync(Path.Combine(_root, b.RelativePath), "edited since the scan!!");

        var outcome = await NewService(db).ExecuteAsync(plan);

        Assert.Equal(0, outcome.Moved);
        Assert.Contains(outcome.Warnings, w => w.Contains("changed since scan"));
        Assert.True(File.Exists(Path.Combine(_root, b.RelativePath)));
    }

    // ---- Near-duplicate regression ---------------------------------------------------------
    // Near-duplicates have DIFFERENT sizes by definition, so the size prefilter marks them
    // SizeUnique and they never reach the SHA-256 stage. The validator then refuses to delete
    // them for being unverified, which made similar-photo cleanup impossible for everyone.
    // The pipeline now verifies group members explicitly; these tests pin both halves down.

    private async Task<(FileRecord Keeper, FileRecord Other, DupGroup Group)> SeedNearDuplicatePairAsync(
        bool hashed)
    {
        await using var db = NewDb();
        var root = new Root { Path = _root, AddedUtc = DateTime.UtcNow };
        db.Roots.Add(root);
        await db.SaveChangesAsync();

        // Deliberately different content and different lengths - a full-size original and a
        // smaller re-encode, exactly the case a near-duplicate group contains.
        var big = await AddFileAsync(db, root.RootId, "holiday.jpg", new string('A', 5000));
        var small = await AddFileAsync(db, root.RootId, "holiday_small.jpg", new string('B', 900));

        if (!hashed)
        {
            // Reproduce the broken state: unique sizes, so stage 2 parked them without reading.
            big.Sha256 = null;
            small.Sha256 = null;
            big.ScanState = ScanState.SizeUnique;
            small.ScanState = ScanState.SizeUnique;
        }
        await db.SaveChangesAsync();

        var group = new DupGroup
        {
            GroupType = GroupType.Near,
            MemberCount = 2,
            WastedBytes = small.SizeBytes,
            CreatedUtc = DateTime.UtcNow,
            ApprovedUtc = DateTime.UtcNow
        };
        group.Members.Add(new DupMember { FileId = big.FileId, IsKeeper = true, KeeperReason = "Highest resolution" });
        group.Members.Add(new DupMember { FileId = small.FileId, IsKeeper = false, Distance = 4 });
        db.DupGroups.Add(group);
        await db.SaveChangesAsync();

        return (big, small, group);
    }

    [Fact]
    public async Task Near_duplicate_group_is_rejected_while_its_members_are_unverified()
    {
        await SeedNearDuplicatePairAsync(hashed: false);

        await using var db = NewDb();
        var builder = new PlanBuilder(Factory);
        var validation = await builder.ValidateAsync(await builder.BuildAsync());

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Violations, v => v.Rule == "Unhashed");
    }

    [Fact]
    public async Task Near_duplicate_group_can_be_cleaned_up_once_its_members_are_verified()
    {
        var (keeper, other, _) = await SeedNearDuplicatePairAsync(hashed: true);

        await using var db = NewDb();
        var builder = new PlanBuilder(Factory);
        var plan = await builder.BuildAsync();
        var validation = await builder.ValidateAsync(plan);

        Assert.True(validation.IsValid,
            "Near-duplicate cleanup must work once members are verified. Violations: " +
            string.Join("; ", validation.Violations.Select(v => $"{v.Rule}:{v.Message}")));

        var outcome = await NewService(db).ExecuteAsync(plan);

        Assert.Equal(1, outcome.Moved);
        Assert.True(File.Exists(Path.Combine(_root, keeper.RelativePath)), "The keeper must survive.");
        Assert.False(File.Exists(Path.Combine(_root, other.RelativePath)));
    }

    [Fact]
    public async Task Near_duplicate_removal_is_not_blocked_by_the_exact_group_hash_rule()
    {
        // Members of a near group are NOT byte-identical, so the "a survivor must share the hash"
        // rule must apply to exact groups only - otherwise it would block every near group.
        await SeedNearDuplicatePairAsync(hashed: true);

        await using var db = NewDb();
        var builder = new PlanBuilder(Factory);
        var validation = await builder.ValidateAsync(await builder.BuildAsync());

        Assert.DoesNotContain(validation.Violations, v => v.Rule == "HashMismatch");
    }

    [Fact]
    public async Task Restore_all_puts_every_quarantined_file_back()
    {
        // A bulk approval can queue tens of thousands of files in one click. Undoing that one row
        // at a time is not a realistic recovery path, so RestoreAll has to actually work.
        var (_, keeper, other, _) = await SeedDuplicatePairAsync();

        await using var db = NewDb();
        var service = NewService(db);
        await service.ExecuteAsync(await new PlanBuilder(Factory).BuildAsync());
        Assert.False(File.Exists(Path.Combine(_root, other.RelativePath)));

        var (restored, skipped, problems) = await service.RestoreAllAsync();

        Assert.Equal(1, restored);
        Assert.Equal(0, skipped);
        Assert.Empty(problems);
        Assert.True(File.Exists(Path.Combine(_root, other.RelativePath)));
        Assert.True(File.Exists(Path.Combine(_root, keeper.RelativePath)));
    }

    [Fact]
    public async Task Restore_all_skips_rather_than_overwrites_an_occupied_path()
    {
        var (_, _, other, _) = await SeedDuplicatePairAsync();

        await using var db = NewDb();
        var service = NewService(db);
        await service.ExecuteAsync(await new PlanBuilder(Factory).BuildAsync());

        // Something else has taken the name in the meantime. Overwriting it would destroy data.
        await File.WriteAllTextAsync(Path.Combine(_root, other.RelativePath), "a different file");

        var (restored, skipped, problems) = await service.RestoreAllAsync();

        Assert.Equal(0, restored);
        Assert.Equal(1, skipped);
        Assert.Contains(problems, p => p.Contains("already exists"));
        Assert.Equal("a different file", await File.ReadAllTextAsync(Path.Combine(_root, other.RelativePath)));
    }

    [Fact]
    public async Task Quarantine_batches_report_what_is_still_recoverable()
    {
        await SeedDuplicatePairAsync();

        await using var db = NewDb();
        var service = NewService(db);
        await service.ExecuteAsync(await new PlanBuilder(Factory).BuildAsync());

        var batch = Assert.Single(await service.ListBatchesAsync());
        Assert.Equal(1, batch.PendingFiles);
        Assert.True(batch.PendingBytes > 0);

        await service.RestoreAllAsync();
        Assert.Empty(await service.ListBatchesAsync());
    }

    public void Dispose()
    {
        _connection.Dispose();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }
}
