namespace PhotoCleanup.Core.Pipeline;

public enum ScanStage
{
    Idle, Starting, Enumerating, SizeFiltering, QuickHashing, FullHashing,
    ImageAnalysis, VideoAnalysis, Grouping, Verifying, Complete, Failed, Cancelled
}

public sealed record ScanLogEntry(DateTime AtUtc, string Text, bool IsWarning = false);

public sealed class ScanProgress
{
    private readonly object _gate = new();
    private readonly List<ScanLogEntry> _log = new();

    public ScanStage Stage { get; set; } = ScanStage.Idle;
    public string Message { get; set; } = "Idle";
    public long Processed { get; set; }
    public long Total { get; set; }
    public long BytesHydrated { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public string? Error { get; set; }

    /// <summary>Counts collected as the scan runs, so a legitimately empty result is legible
    /// rather than looking like a failure.</summary>
    /// <summary>Directory entries yielded by this run's walk. Deliberately reported alongside the
    /// catalogue count: if the two disagree, something is wrong and it should be visible.</summary>
    public long EnumeratedThisRun { get; set; }
    public long FilesSeen { get; set; }
    public long PlaceholdersSkipped { get; set; }
    public long FilesHashed { get; set; }
    public long GroupsFound { get; set; }

    /// <summary>Some stages cannot know their total up front (enumeration in particular).
    /// The UI shows a moving bar rather than a bar frozen at 0%.</summary>
    public bool IsIndeterminate => Total <= 0 && IsActive;

    public bool IsActive => Stage is not (ScanStage.Idle or ScanStage.Complete
                                          or ScanStage.Failed or ScanStage.Cancelled);

    public double Percent => Total <= 0 ? 0 : Math.Min(100d, Processed * 100d / Total);

    public TimeSpan? Elapsed => StartedUtc is null
        ? null
        : (FinishedUtc ?? DateTime.UtcNow) - StartedUtc.Value;

    /// <summary>Appends a line to the running log. Bounded so a long scan cannot grow without limit.</summary>
    public void Log(string text, bool isWarning = false)
    {
        lock (_gate)
        {
            _log.Add(new ScanLogEntry(DateTime.UtcNow, text, isWarning));
            if (_log.Count > 300) _log.RemoveRange(0, _log.Count - 300);
        }
    }

    public IReadOnlyList<ScanLogEntry> Snapshot()
    {
        lock (_gate) return _log.ToArray();
    }

    public void Reset()
    {
        lock (_gate) _log.Clear();
        Stage = ScanStage.Starting;
        Message = "Starting...";
        Processed = Total = BytesHydrated = 0;
        EnumeratedThisRun = FilesSeen = PlaceholdersSkipped = FilesHashed = GroupsFound = 0;
        Error = null;
        StartedUtc = DateTime.UtcNow;
        FinishedUtc = null;
    }
}
