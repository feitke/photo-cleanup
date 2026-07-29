using Microsoft.Extensions.Logging.Abstractions;
using PhotoCleanup.Core.Options;
using PhotoCleanup.Core.Pipeline;
using PhotoCleanup.Core.Scanning;
using Xunit;

namespace PhotoCleanup.Tests;

public sealed class FileSystemScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcscan_" + Guid.NewGuid().ToString("N")[..8]);

    public FileSystemScannerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        Directory.CreateDirectory(Path.Combine(_root, ".photocleanup-quarantine"));
        File.WriteAllText(Path.Combine(_root, "a.jpg"), new string('x', 10_000));
        File.WriteAllText(Path.Combine(_root, "sub", "b.jpg"), new string('y', 10_000));
        File.WriteAllText(Path.Combine(_root, "tiny.jpg"), "x");
        File.WriteAllText(Path.Combine(_root, ".photocleanup-quarantine", "old.jpg"), new string('z', 10_000));
    }

    private static PhotoCleanupOptions Opts() => new() { MinFileSizeBytes = 4096 };

    private List<ScannedFile> Scan() =>
        new FileSystemScanner(Opts(), NullLogger<FileSystemScanner>.Instance)
            .Enumerate(_root).ToList();

    [Fact]
    public void Finds_files_recursively()
    {
        var names = Scan().Select(f => f.FileName).OrderBy(x => x).ToList();
        Assert.Contains("a.jpg", names);
        Assert.Contains("b.jpg", names);
    }

    [Fact]
    public void Produces_relative_paths_below_the_root()
    {
        var sub = Scan().Single(f => f.FileName == "b.jpg");
        Assert.Equal(Path.Combine("sub", "b.jpg"), sub.RelativePath);
        Assert.False(Path.IsPathRooted(sub.RelativePath));
    }

    [Fact]
    public void Skips_files_below_the_minimum_size()
        => Assert.DoesNotContain("tiny.jpg", Scan().Select(f => f.FileName));

    [Fact]
    public void Skips_the_quarantine_folder_so_cleanups_are_not_rescanned()
        => Assert.DoesNotContain("old.jpg", Scan().Select(f => f.FileName));

    [Fact]
    public void Reports_sizes_and_extensions()
    {
        var a = Scan().Single(f => f.FileName == "a.jpg");
        Assert.Equal(10_000, a.SizeBytes);
        Assert.Equal(".jpg", a.Extension);
    }

    [Fact]
    public void Returns_nothing_for_an_empty_folder_without_throwing()
    {
        var empty = Path.Combine(_root, "empty");
        Directory.CreateDirectory(empty);
        Assert.Empty(new FileSystemScanner(Opts(), NullLogger<FileSystemScanner>.Instance).Enumerate(empty));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }
}

/// <summary>
/// Preflight exists because the original failure mode was invisible: a bad path or an unreachable
/// SQL Server left the progress bar at 0% with no message until a driver timeout expired.
/// </summary>
public class ScanPreflightTests
{
    private const string UnreachableSql =
        "Server=192.0.2.1,1433;Database=x;User Id=u;Password=p;TrustServerCertificate=True;Connect Timeout=1";

    [Fact]
    public async Task Reports_a_fatal_issue_when_no_roots_are_configured()
    {
        var issues = await ScanPreflight.RunAsync(new PhotoCleanupOptions { Roots = [] }, UnreachableSql);
        Assert.Contains(issues, i => i.IsFatal && i.Title.Contains("No folders"));
    }

    [Fact]
    public async Task Reports_a_fatal_issue_when_a_configured_folder_does_not_exist()
    {
        var missing = Path.Combine(Path.GetTempPath(), "definitely_not_here_" + Guid.NewGuid().ToString("N"));
        var issues = await ScanPreflight.RunAsync(new PhotoCleanupOptions { Roots = [missing] }, UnreachableSql);

        Assert.Contains(issues, i => i.IsFatal && i.Title.Contains("Folder not found"));
    }

    [Fact]
    public async Task Reports_a_fatal_issue_when_sql_server_cannot_be_reached()
    {
        var issues = await ScanPreflight.RunAsync(
            new PhotoCleanupOptions { Roots = [Path.GetTempPath()] }, UnreachableSql);

        Assert.Contains(issues, i => i.IsFatal && i.Title.Contains("SQL Server"));
    }

    [Fact]
    public async Task Does_not_flag_a_folder_that_exists_and_is_readable()
    {
        var issues = await ScanPreflight.RunAsync(
            new PhotoCleanupOptions { Roots = [Path.GetTempPath()] }, UnreachableSql);

        Assert.DoesNotContain(issues, i => i.Title.Contains("Folder not found") || i.Title.Contains("Cannot read"));
    }
}

public class ScanProgressTests
{
    [Fact]
    public void Is_indeterminate_while_a_stage_has_no_known_total()
    {
        var p = new ScanProgress();
        p.Reset();
        p.Stage = ScanStage.Enumerating;

        // The original bug: Total is unknowable during enumeration, so a percentage-based bar sat
        // at 0% and the UI looked dead.
        Assert.True(p.IsIndeterminate);
        Assert.True(p.IsActive);
    }

    [Fact]
    public void Is_not_indeterminate_once_a_total_is_known()
    {
        var p = new ScanProgress();
        p.Reset();
        p.Stage = ScanStage.FullHashing;
        p.Total = 100;
        p.Processed = 25;

        Assert.False(p.IsIndeterminate);
        Assert.Equal(25d, p.Percent);
    }

    [Fact]
    public void Reset_clears_previous_state_so_a_rerun_starts_clean()
    {
        var p = new ScanProgress();
        p.Log("old entry");
        p.Error = "old failure";
        p.Stage = ScanStage.Failed;

        p.Reset();

        Assert.Empty(p.Snapshot());
        Assert.Null(p.Error);
        Assert.Equal(ScanStage.Starting, p.Stage);
        Assert.NotNull(p.StartedUtc);
    }

    [Fact]
    public void Log_is_bounded_so_a_long_scan_cannot_grow_without_limit()
    {
        var p = new ScanProgress();
        for (var i = 0; i < 1000; i++) p.Log($"entry {i}");

        var snapshot = p.Snapshot();
        Assert.True(snapshot.Count <= 300);
        Assert.Equal("entry 999", snapshot[^1].Text);
    }

    [Fact]
    public void Completed_stages_are_not_active()
    {
        var p = new ScanProgress { Stage = ScanStage.Complete };
        Assert.False(p.IsActive);
        Assert.False(p.IsIndeterminate);
    }
}

/// <summary>
/// A scan that silently catalogues a fraction of what it walked is the worst kind of bug: the
/// numbers look plausible and nothing errors. ReconcileResult exists so the pipeline can check
/// its own arithmetic instead of assuming.
/// </summary>
public class ReconcileResultTests
{
    private static PhotoCleanup.Core.Scanning.ScanBulkWriter.ReconcileResult Result(
        int staged, int stagedDistinct, int rootLive) =>
        new(staged, stagedDistinct, Inserted: 0, Changed: 0, Missing: 0,
            RootTotal: rootLive, RootLive: rootLive);

    [Fact]
    public void No_discrepancy_when_the_catalogue_accounts_for_every_staged_path()
        => Assert.False(Result(520_408, 520_408, 520_408).HasDiscrepancy);

    [Fact]
    public void Discrepancy_when_the_catalogue_holds_fewer_rows_than_were_staged()
    {
        // The exact shape of the reported failure: a walk yielding half a million entries while
        // the catalogue reports thirty thousand.
        Assert.True(Result(520_408, 520_408, 29_910).HasDiscrepancy);
    }

    [Fact]
    public void Repeated_paths_are_detectable_separately_from_a_discrepancy()
    {
        // A directory junction pointing back inside the tree makes the walk revisit files. The
        // catalogue is then correct while the walk count is inflated, which is a different
        // problem and must not be reported as rows being lost.
        var r = Result(520_408, 29_910, 29_910);

        Assert.False(r.HasDiscrepancy);
        Assert.True(r.Staged > r.StagedDistinct);
    }
}
