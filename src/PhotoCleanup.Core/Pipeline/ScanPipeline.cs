using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Grouping;
using PhotoCleanup.Core.Hashing;
using PhotoCleanup.Core.Metadata;
using PhotoCleanup.Core.Options;
using PhotoCleanup.Core.Scanning;
using PhotoCleanup.Core.Video;

namespace PhotoCleanup.Core.Pipeline;

/// <summary>
/// The five-stage scan. The ordering exists to avoid reading the library:
///
///   1 Enumerate      directory entries only, nothing opened
///   2 Size prefilter pure SQL - a file with a unique byte length cannot be an exact duplicate,
///                    which typically eliminates most of the corpus before any I/O
///   3 Quick hash     64 KB from each end of the survivors
///   4 SHA-256        only for quick-hash collisions, so whole-file reads stay rare
///   5 Image analysis EXIF plus perceptual hash
///   6 Video analysis ffprobe metadata plus frame-sampled fingerprints - the most expensive stage
///
/// Every stage is resumable: work is selected by ScanState, so an interrupted run picks up where
/// it stopped rather than starting again.
/// </summary>
public sealed class ScanPipeline(
    IDbContextFactory<PhotoCleanupDbContext> dbFactory,
    PhotoCleanupOptions options,
    string connectionString,
    ILoggerFactory loggerFactory)
{
    private readonly ILogger<ScanPipeline> _logger = loggerFactory.CreateLogger<ScanPipeline>();
    private const int UpdateBatchSize = 2000;

    public async Task RunAsync(ScanProgress progress, Action onChanged, CancellationToken ct)
    {
        try
        {
            progress.Stage = ScanStage.Starting;
            progress.Message = "Checking configuration...";
            progress.Log("Scan requested.");
            onChanged();

            // Fail fast and specifically. Without this, a bad path or an unreachable SQL Server
            // shows up only as a bar sitting at 0% until a driver timeout expires.
            var issues = await ScanPreflight.RunAsync(options, connectionString, ct);
            foreach (var issue in issues)
                progress.Log($"{issue.Title}: {issue.Detail}", isWarning: true);

            var fatal = issues.Where(i => i.IsFatal).ToList();
            if (fatal.Count > 0)
            {
                progress.Stage = ScanStage.Failed;
                progress.Error = string.Join("\n\n", fatal.Select(f => $"{f.Title}\n{f.Detail}"));
                progress.Message = "Scan could not start.";
                progress.FinishedUtc = DateTime.UtcNow;
                onChanged();
                return;
            }

            progress.Log($"Configuration OK. Scanning: {string.Join(", ", options.Roots)}");
            onChanged();

            await EnumerateAsync(progress, onChanged, ct);
            await ApplySizePrefilterAsync(progress, onChanged, ct);
            await QuickHashStageAsync(progress, onChanged, ct);
            await FullHashStageAsync(progress, onChanged, ct);
            await ImageAnalysisStageAsync(progress, onChanged, ct);
            await VideoAnalysisStageAsync(progress, onChanged, ct);
            await GroupingStageAsync(progress, onChanged, ct);
            await VerifyGroupMembersStageAsync(progress, onChanged, ct);

            progress.Stage = ScanStage.Complete;
            progress.Message = await BuildSummaryAsync(progress, ct);
            progress.Log(progress.Message);
        }
        catch (OperationCanceledException)
        {
            progress.Stage = ScanStage.Cancelled;
            progress.Message = "Scan cancelled. Progress is saved; re-running resumes from here.";
            progress.Log(progress.Message, isWarning: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Scan failed");
            progress.Stage = ScanStage.Failed;
            progress.Error = ex.ToString();
            progress.Message = "Scan failed: " + ex.Message;
            progress.Log(progress.Message, isWarning: true);
        }
        finally
        {
            progress.FinishedUtc = DateTime.UtcNow;
            onChanged();
        }
    }

    /// <summary>
    /// Spells out what the scan actually did, reading the numbers back out of the database rather
    /// than trusting in-memory counters. The counters describe what the walk *saw*; the database
    /// describes what was actually catalogued. Reporting the database means the summary line and
    /// the dashboard cards can never contradict each other - and reporting the walk count beside
    /// it means a discrepancy shows up instead of hiding.
    /// </summary>
    private async Task<string> BuildSummaryAsync(ScanProgress p, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var live = db.Files.AsNoTracking().Where(f => !f.IsMissing);

        p.FilesSeen = await live.CountAsync(ct);
        p.PlaceholdersSkipped = await live.CountAsync(f => f.IsPlaceholder, ct);
        p.FilesHashed = await live.CountAsync(f => f.Sha256 != null, ct);
        p.GroupsFound = await db.DupGroups.AsNoTracking().CountAsync(g => g.ResolvedUtc == null, ct);

        var parts = new List<string>
        {
            $"{p.FilesSeen:N0} file(s) in the catalogue",
            $"{p.FilesHashed:N0} verified with SHA-256",
            $"{p.GroupsFound:N0} duplicate group(s)"
        };

        if (p.PlaceholdersSkipped > 0)
            parts.Add($"{p.PlaceholdersSkipped:N0} cloud-only (never downloaded, cannot be deduplicated)");

        var summary = "Scan complete: " + string.Join(", ", parts) + ".";

        if (p.EnumeratedThisRun != p.FilesSeen)
            summary += $" (This run's walk yielded {p.EnumeratedThisRun:N0} entries; " +
                       $"the catalogue holds {p.FilesSeen:N0}. A difference is expected when folders " +
                       "have changed between scans, or when other folders were scanned previously.)";

        return summary;
    }

    // ---- Stage 1 -------------------------------------------------------------------------
    private async Task EnumerateAsync(ScanProgress p, Action onChanged, CancellationToken ct)
    {
        p.Stage = ScanStage.Enumerating;
        p.Processed = 0;
        p.Total = 0;
        p.Message = "Reading directory entries (no files are opened)...";
        onChanged();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        foreach (var rootPath in options.Roots)
        {
            var full = Path.GetFullPath(rootPath);
            if (!Directory.Exists(full))
            {
                _logger.LogWarning("Configured root does not exist: {Root}", full);
                p.Log($"Skipped - folder does not exist: {full}", isWarning: true);
                continue;
            }

            var root = await db.Roots.FirstOrDefaultAsync(r => r.Path == full, ct);
            if (root is null)
            {
                root = new Root { Path = full, AddedUtc = DateTime.UtcNow };
                db.Roots.Add(root);
                await db.SaveChangesAsync(ct);
            }

            p.Message = $"Reading directory entries under {full}...";
            p.Log($"Enumerating {full}");
            onChanged();

            var scanner = new FileSystemScanner(options, loggerFactory.CreateLogger<FileSystemScanner>());
            await using var writer = await ScanBulkWriter.CreateAsync(connectionString, options, root.RootId, ct);

            foreach (var file in scanner.Enumerate(full, ct))
            {
                await writer.AddAsync(file, ct);
                p.Processed++;
                p.EnumeratedThisRun = p.Processed;

                // Enumeration cannot know its total up front, so the bar is indeterminate and the
                // count is the only signal the user has. Update it often enough to look alive.
                if (p.Processed % 250 == 0)
                {
                    p.Message = $"Enumerated {p.Processed:N0} files so far...";
                    onChanged();
                }
            }

            var r = await writer.ReconcileAsync(ct);
            root.LastScanUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "{Root}: staged {Staged} ({Distinct} distinct), {Inserted} new, {Changed} changed, " +
                "{Missing} no longer present, catalogue now {Live} live of {Total}",
                full, r.Staged, r.StagedDistinct, r.Inserted, r.Changed, r.Missing, r.RootLive, r.RootTotal);

            p.Log($"{full}: walked {r.Staged:N0} file(s) ({r.StagedDistinct:N0} distinct paths) - " +
                  $"{r.Inserted:N0} new, {r.Changed:N0} changed, {r.Missing:N0} no longer present. " +
                  $"Catalogue now holds {r.RootLive:N0} live row(s) for this folder.");

            if (r.Staged != r.StagedDistinct)
                p.Log($"{full}: the walk returned {r.Staged - r.StagedDistinct:N0} repeated path(s). " +
                      "That usually means a directory junction or symbolic link points back inside " +
                      "the folder, making the walk revisit the same files.", isWarning: true);

            if (r.HasDiscrepancy)
                p.Log($"{full}: MISMATCH - the walk staged {r.StagedDistinct:N0} distinct path(s) but " +
                      $"the catalogue holds {r.RootLive:N0} live row(s) for this folder. Rows are being " +
                      "lost or wrongly flagged as missing; see /_diag/stats for a breakdown.",
                      isWarning: true);
        }

        p.Message = $"Enumerated {p.Processed:N0} files.";
        onChanged();
    }

    // ---- Stage 2 -------------------------------------------------------------------------
    private async Task ApplySizePrefilterAsync(ScanProgress p, Action onChanged, CancellationToken ct)
    {
        p.Stage = ScanStage.SizeFiltering;
        p.Message = "Applying size prefilter...";
        onChanged();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Placeholders under the Skip policy are parked before anything can try to open them.
        if (options.PlaceholderPolicy == PlaceholderPolicy.Skip)
        {
            var skipped = await db.Files
                .Where(f => f.IsPlaceholder && !f.IsQuarantined && f.ScanState == ScanState.Enumerated)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(f => f.ScanState, ScanState.Skipped)
                    .SetProperty(f => f.ScanError, "Cloud-only placeholder; not read (policy: Skip)"), ct);

            if (skipped > 0)
            {
                _logger.LogInformation("Skipped {Count} cloud placeholders without reading them", skipped);
                p.PlaceholdersSkipped = skipped;
                p.Log($"{skipped:N0} file(s) are cloud-only placeholders and were NOT read " +
                      "(PlaceholderPolicy = Skip). They cannot be deduplicated until they are " +
                      "downloaded. Right-click the folder in File Explorer and choose " +
                      "\"Always keep on this device\", then scan again.", isWarning: true);
            }
        }

        // A unique byte length cannot collide with anything, so these files never need to be read.
        const string sql = """
            WITH SizeCounts AS (
                SELECT SizeBytes FROM dbo.Files
                WHERE IsQuarantined = 0 AND IsMissing = 0 AND ScanState IN (0, 1)
                GROUP BY SizeBytes HAVING COUNT(*) = 1
            )
            UPDATE F SET F.ScanState = 1
            FROM dbo.Files F INNER JOIN SizeCounts S ON F.SizeBytes = S.SizeBytes
            WHERE F.IsQuarantined = 0 AND F.IsMissing = 0 AND F.ScanState = 0;
            """;
        var unique = await db.Database.ExecuteSqlRawAsync(sql, ct);

        var remaining = await db.Files.CountAsync(
            f => f.ScanState == ScanState.Enumerated && !f.IsQuarantined && !f.IsMissing, ct);

        p.Message = $"{unique:N0} file(s) have a unique size and need no reading. {remaining:N0} candidate(s) remain.";
        p.Log(p.Message);
        onChanged();
    }

    // ---- Stage 3 -------------------------------------------------------------------------
    private async Task QuickHashStageAsync(ScanProgress p, Action onChanged, CancellationToken ct)
    {
        p.Stage = ScanStage.QuickHashing;
        onChanged();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var work = await db.Files
            .Where(f => f.ScanState == ScanState.Enumerated && !f.IsQuarantined && !f.IsMissing)
            .Select(f => new WorkItem(f.FileId, f.Root!.Path + Path.DirectorySeparatorChar + f.RelativePath,
                                      f.SizeBytes, f.IsPlaceholder, f.Extension))
            .ToListAsync(ct);

        await RunFileStageAsync(p, onChanged, work, options.IoConcurrency, "Quick-hashing", async (item, token) =>
        {
            var qh = await FileHasher.ComputeQuickHashAsync(item.Path, item.SizeBytes, token);
            return new HashUpdate(item.FileId, qh, null, null, (byte)ScanState.QuickHashed, null);
        }, ct);
    }

    // ---- Stage 4 -------------------------------------------------------------------------
    private async Task FullHashStageAsync(ScanProgress p, Action onChanged, CancellationToken ct)
    {
        p.Stage = ScanStage.FullHashing;
        onChanged();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Only quick-hash collisions can be byte-identical, so only they earn a full read.
        var work = await db.Files
            .Where(f => f.ScanState == ScanState.QuickHashed && !f.IsQuarantined && !f.IsMissing)
            .Where(f => db.Files.Count(o => o.QuickHash == f.QuickHash
                                         && !o.IsQuarantined && !o.IsMissing) > 1)
            .Select(f => new WorkItem(f.FileId, f.Root!.Path + Path.DirectorySeparatorChar + f.RelativePath,
                                      f.SizeBytes, f.IsPlaceholder, f.Extension))
            .ToListAsync(ct);

        await RunFileStageAsync(p, onChanged, work, options.IoConcurrency, "Hashing (SHA-256)", async (item, token) =>
        {
            var sha = await FileHasher.ComputeSha256Async(item.Path, token);
            return new HashUpdate(item.FileId, null, sha, null, (byte)ScanState.Hashed, null);
        }, ct);

        p.FilesHashed = work.Count;

        // Files whose quick hash was unique are provably not exact duplicates.
        await db.Files
            .Where(f => f.ScanState == ScanState.QuickHashed && !f.IsQuarantined && !f.IsMissing)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.ScanState, ScanState.SizeUnique), ct);
    }

    // ---- Stage 5 -------------------------------------------------------------------------
    private async Task ImageAnalysisStageAsync(ScanProgress p, Action onChanged, CancellationToken ct)
    {
        p.Stage = ScanStage.ImageAnalysis;
        onChanged();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var work = await db.Files
            .Where(f => f.IsImage && f.PHash == null && !f.IsQuarantined && !f.IsMissing && !f.IsPlaceholder)
            .Select(f => new WorkItem(f.FileId, f.Root!.Path + Path.DirectorySeparatorChar + f.RelativePath,
                                      f.SizeBytes, f.IsPlaceholder, f.Extension))
            .ToListAsync(ct);

        p.Processed = 0;
        p.Total = work.Count;
        p.Message = $"Analysing {work.Count:N0} images (EXIF + perceptual hash)...";
        onChanged();

        var metaBag = new System.Collections.Concurrent.ConcurrentBag<(long FileId, ExifSummary Exif)>();
        var updates = new System.Collections.Concurrent.ConcurrentBag<HashUpdate>();

        await Parallel.ForEachAsync(work,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.CpuConcurrency), CancellationToken = ct },
            async (item, token) =>
            {
                var exif = ExifReader.TryRead(item.Path);
                if (exif is not null) metaBag.Add((item.FileId, exif));

                var phash = await PerceptualHash.ComputeAsync(item.Path, token);
                updates.Add(new HashUpdate(item.FileId, null, null,
                    phash is null ? null : PerceptualHash.ToBytes(phash),
                    (byte)ScanState.Hashed,
                    phash is null ? "Perceptual hash unavailable (unsupported, corrupt, or a featureless image)" : null));

                var done = Interlocked.Increment(ref _analysed);
                if (done % 50 == 0)
                {
                    p.Processed = done;
                    p.Message = $"Analysed {done:N0} of {work.Count:N0} images...";
                    onChanged();
                }
            });

        _analysed = 0;

        // pHash is written by the bulk updater; EXIF goes through EF because ImageMeta is a
        // one-to-one child row and the volume is far lower.
        foreach (var chunk in updates.Chunk(UpdateBatchSize))
            await HashBulkUpdater.ApplyAsync(connectionString, chunk, ct);

        foreach (var chunk in metaBag.Chunk(1000))
        {
            var ids = chunk.Select(c => c.FileId).ToList();
            var existing = await db.ImageMeta.Where(m => ids.Contains(m.FileId)).ToDictionaryAsync(m => m.FileId, ct);

            foreach (var (fileId, exif) in chunk)
            {
                if (!existing.TryGetValue(fileId, out var meta))
                {
                    meta = new ImageMeta { FileId = fileId };
                    db.ImageMeta.Add(meta);
                }
                meta.Width = exif.Width;
                meta.Height = exif.Height;
                meta.DateTakenUtc = exif.DateTakenUtc;
                meta.CameraMake = exif.CameraMake;
                meta.CameraModel = exif.CameraModel;
                meta.Orientation = exif.Orientation;
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        p.Processed = work.Count;
        p.Message = $"Analysed {work.Count:N0} images.";
        onChanged();
    }

    private int _analysed;

    // ---- Stage 6: video ------------------------------------------------------------------
    private async Task VideoAnalysisStageAsync(ScanProgress p, Action onChanged, CancellationToken ct)
    {
        p.Stage = ScanStage.VideoAnalysis;
        onChanged();

        if (!options.EnableVideoFingerprinting)
        {
            p.Message = "Video fingerprinting disabled in settings. Exact video duplicates are still detected.";
            onChanged();
            return;
        }

        var locator = new FfmpegLocator(options.FfmpegDirectory);
        if (!locator.IsAvailable)
        {
            // Not an error. Exact video duplicates were already found by SHA-256; only
            // near-duplicate video detection needs a decoder.
            _logger.LogWarning("{Status}", locator.StatusMessage);
            p.Message = locator.StatusMessage;
            onChanged();
            return;
        }

        var probe = new VideoProbe(locator);
        var fingerprinter = new VideoFingerprinter(locator);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var work = await db.Files
            .Where(f => f.IsVideo && f.VideoFingerprint == null
                     && !f.IsQuarantined && !f.IsMissing && !f.IsPlaceholder)
            .Select(f => new WorkItem(f.FileId, f.Root!.Path + Path.DirectorySeparatorChar + f.RelativePath,
                                      f.SizeBytes, f.IsPlaceholder, f.Extension))
            .ToListAsync(ct);

        p.Processed = 0;
        p.Total = work.Count;
        p.Message = $"Analysing {work.Count:N0} video(s) with ffmpeg...";
        onChanged();

        if (work.Count == 0) return;

        var samplePoints = BuildSamplePoints(options.VideoFrameSamples);
        var metaBag = new System.Collections.Concurrent.ConcurrentBag<(long FileId, VideoInfo Info)>();
        var updates = new System.Collections.Concurrent.ConcurrentBag<HashUpdate>();
        var processed = 0;

        // ffmpeg is itself multi-threaded, so spawning one process per core oversubscribes the
        // machine badly. Half the cores keeps the box usable and is no slower in practice.
        var videoConcurrency = Math.Max(1, options.CpuConcurrency / 2);

        await Parallel.ForEachAsync(work,
            new ParallelOptions { MaxDegreeOfParallelism = videoConcurrency, CancellationToken = ct },
            async (item, token) =>
            {
                try
                {
                    var info = await probe.ProbeAsync(item.Path, token);
                    if (info is not null) metaBag.Add((item.FileId, info));

                    ulong[]? fingerprint = null;
                    if (info is not null && info.DurationSeconds >= options.MinVideoDurationSeconds)
                        fingerprint = await fingerprinter.ComputeAsync(
                            item.Path, info.DurationSeconds, samplePoints, token);

                    updates.Add(new HashUpdate(item.FileId, null, null, null,
                        (byte)ScanState.Hashed,
                        fingerprint is null ? "Video fingerprint unavailable (unreadable, too short, or blank)" : null)
                        { VideoFingerprint = fingerprint is null ? null : VideoFingerprinter.ToBytes(fingerprint) });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    updates.Add(new HashUpdate(item.FileId, null, null, null, (byte)ScanState.Hashed,
                        Truncate("Video analysis failed: " + ex.Message, 400)));
                }

                var done = Interlocked.Increment(ref processed);
                if (done % 5 == 0)
                {
                    p.Processed = done;
                    p.Message = $"Analysed {done:N0} of {work.Count:N0} videos...";
                    onChanged();
                }
            });

        foreach (var chunk in updates.Chunk(UpdateBatchSize))
            await HashBulkUpdater.ApplyAsync(connectionString, chunk, ct);

        foreach (var chunk in metaBag.Chunk(1000))
        {
            var ids = chunk.Select(c => c.FileId).ToList();
            var existing = await db.VideoMeta.Where(m => ids.Contains(m.FileId)).ToDictionaryAsync(m => m.FileId, ct);

            foreach (var (fileId, info) in chunk)
            {
                if (!existing.TryGetValue(fileId, out var meta))
                {
                    meta = new VideoMeta { FileId = fileId };
                    db.VideoMeta.Add(meta);
                }
                meta.Width = info.Width;
                meta.Height = info.Height;
                meta.DurationSeconds = info.DurationSeconds;
                meta.Bitrate = info.Bitrate;
                meta.Codec = info.Codec;
                meta.FrameRate = info.FrameRate;
                meta.RecordedUtc = info.RecordedUtc;
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        p.Processed = work.Count;
        p.Message = $"Analysed {work.Count:N0} video(s).";
        onChanged();
    }

    /// <summary>Evenly spaced fractions of the runtime, avoiding the first and last 10% where
    /// videos so often open on black and end on a fade.</summary>
    internal static double[] BuildSamplePoints(int count)
    {
        if (count <= 1) return [0.5];
        var points = new double[count];
        for (var i = 0; i < count; i++) points[i] = 0.10 + 0.80 * i / (count - 1);
        return points;
    }

    // ---- Stage 7 -------------------------------------------------------------------------
    private async Task GroupingStageAsync(ScanProgress p, Action onChanged, CancellationToken ct)
    {
        p.Stage = ScanStage.Grouping;
        p.Message = "Building duplicate groups...";
        onChanged();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var builder = new GroupBuilder(db, options, loggerFactory.CreateLogger<GroupBuilder>());

        var exact = await builder.BuildExactGroupsAsync(ct);
        p.Message = $"{exact:N0} exact duplicate group(s). Finding near-duplicates...";
        onChanged();

        var near = await builder.BuildNearGroupsAsync(ct);
        p.Message = $"{exact:N0} exact, {near:N0} near-duplicate image group(s). Comparing videos...";
        onChanged();

        var nearVideo = await builder.BuildNearVideoGroupsAsync(ct);
        p.Message = $"{nearVideo:N0} near-duplicate video group(s). Matching filenames...";
        onChanged();

        var name = await builder.BuildNameGroupsAsync(ct);
        p.GroupsFound = exact + near + nearVideo + name;
        p.Message = $"Grouping complete: {exact:N0} exact, {near:N0} near image, " +
                    $"{nearVideo:N0} near video, {name:N0} name-similar.";
        p.Log(p.Message);
        onChanged();
    }

    // ---- Stage 8: verify group members --------------------------------------------------
    /// <summary>
    /// Computes SHA-256 for every file that ended up in a duplicate group but does not yet have one.
    ///
    /// This stage exists because the size prefilter and the safety validator were, without it,
    /// mutually incompatible. Stage 2 marks any file with a unique byte length as SizeUnique and
    /// never reads it - correct, because a unique size cannot be an exact duplicate. But
    /// near-duplicates have different sizes *by definition*: that is exactly what makes them near
    /// rather than exact. So every similar-photo and similar-video candidate reached the review
    /// screen with no SHA-256, and the validator - which refuses to delete anything it has not
    /// verified - rejected all of them. Near-duplicate cleanup was impossible.
    ///
    /// Hashing only actual group members keeps this cheap: it is a tiny fraction of the library,
    /// and it preserves the rule that nothing is ever deleted without having been read in full.
    /// </summary>
    private async Task VerifyGroupMembersStageAsync(ScanProgress p, Action onChanged, CancellationToken ct)
    {
        p.Stage = ScanStage.Verifying;
        onChanged();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // EXISTS rather than a join plus Distinct: one clean semi-join, no risk of duplicate rows
        // and no parameter list that grows with the number of groups.
        var work = await db.Files
            .Where(f => f.Sha256 == null && !f.IsPlaceholder && !f.IsMissing && !f.IsQuarantined)
            .Where(f => db.DupMembers.Any(m => m.FileId == f.FileId && m.Group!.ResolvedUtc == null))
            .Select(f => new WorkItem(f.FileId, f.Root!.Path + Path.DirectorySeparatorChar + f.RelativePath,
                                      f.SizeBytes, f.IsPlaceholder, f.Extension))
            .ToListAsync(ct);

        if (work.Count == 0)
        {
            p.Message = "All group members are already verified.";
            onChanged();
            return;
        }

        p.Log($"Verifying {work.Count:N0} duplicate-group member(s) with SHA-256 so they can be " +
              "safely acted on.");

        await RunFileStageAsync(p, onChanged, work, options.IoConcurrency,
            "Verifying group members (SHA-256)", async (item, token) =>
            {
                var sha = await FileHasher.ComputeSha256Async(item.Path, token);
                return new HashUpdate(item.FileId, null, sha, null, (byte)ScanState.Hashed, null);
            }, ct);
    }

    // ---- Shared stage driver -------------------------------------------------------------
    private sealed record WorkItem(long FileId, string Path, long SizeBytes, bool IsPlaceholder, string Extension);

    private async Task RunFileStageAsync(
        ScanProgress p, Action onChanged, List<WorkItem> work, int concurrency, string label,
        Func<WorkItem, CancellationToken, Task<HashUpdate>> compute, CancellationToken ct)
    {
        p.Processed = 0;
        p.Total = work.Count;
        p.Message = $"{label}: {work.Count:N0} file(s)...";
        p.Log($"{label}: {work.Count:N0} file(s) to process.");
        onChanged();

        if (work.Count == 0) return;

        var results = new System.Collections.Concurrent.ConcurrentBag<HashUpdate>();
        var processed = 0;
        long hydrated = 0;
        var budgetStopped = false;

        await Parallel.ForEachAsync(work,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, concurrency), CancellationToken = ct },
            async (item, token) =>
            {
                if (item.IsPlaceholder)
                {
                    if (options.PlaceholderPolicy == PlaceholderPolicy.Skip)
                    {
                        results.Add(new HashUpdate(item.FileId, null, null, null, (byte)ScanState.Skipped,
                            "Cloud-only placeholder; not read (policy: Skip)"));
                        return;
                    }

                    // Hydration budget: a hard ceiling on how much this scan may pull from the cloud.
                    if (options.MaxHydrationBytes > 0)
                    {
                        var after = Interlocked.Add(ref hydrated, item.SizeBytes);
                        if (after > options.MaxHydrationBytes)
                        {
                            Interlocked.Add(ref hydrated, -item.SizeBytes);
                            budgetStopped = true;
                            results.Add(new HashUpdate(item.FileId, null, null, null, (byte)ScanState.Skipped,
                                "Skipped: hydration budget exhausted"));
                            return;
                        }
                        p.BytesHydrated = Interlocked.Read(ref hydrated);
                    }
                }

                try
                {
                    results.Add(await compute(item, token));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    results.Add(new HashUpdate(item.FileId, null, null, null, (byte)ScanState.Error,
                        Truncate(ex.Message, 400)));
                }

                var done = Interlocked.Increment(ref processed);
                if (done % 50 == 0 || done == work.Count)
                {
                    p.Processed = done;
                    p.Message = $"{label}: {done:N0} of {work.Count:N0}...";
                    onChanged();
                }
            });

        foreach (var chunk in results.Chunk(UpdateBatchSize))
            await HashBulkUpdater.ApplyAsync(connectionString, chunk, ct);

        p.Processed = work.Count;
        p.Message = budgetStopped
            ? $"{label} finished early: hydration budget reached."
            : $"{label}: {work.Count:N0} file(s) done.";
        onChanged();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
