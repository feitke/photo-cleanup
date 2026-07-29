namespace PhotoCleanup.Core.Options;

/// <summary>How the scanner treats OneDrive / cloud "Files On-Demand" placeholders.</summary>
public enum PlaceholderPolicy
{
    /// <summary>Never open a placeholder. They are catalogued but never hashed, and therefore
    /// never eligible for deletion. This is the default: it cannot trigger a download.</summary>
    Skip = 0,

    /// <summary>Open placeholders, accepting that the cloud provider will download (hydrate) them.
    /// Bounded by <see cref="PhotoCleanupOptions.MaxHydrationBytes"/>.</summary>
    Hydrate = 1
}

public sealed class PhotoCleanupOptions
{
    public const string SectionName = "PhotoCleanup";

    /// <summary>Folders to scan. Nothing outside these roots is ever read or modified.</summary>
    public List<string> Roots { get; set; } = new();

    /// <summary>Where quarantined files are moved. Keep this INSIDE the OneDrive-synced tree so the
    /// quarantine is itself backed up. Relative paths are resolved against the first root.</summary>
    public string QuarantineFolderName { get; set; } = ".photocleanup-quarantine";

    public PlaceholderPolicy PlaceholderPolicy { get; set; } = PlaceholderPolicy.Skip;

    /// <summary>Hard ceiling on bytes hydrated from the cloud in a single scan. 0 = unlimited.</summary>
    public long MaxHydrationBytes { get; set; } = 0;

    /// <summary>Concurrent file readers for the quick-hash and SHA-256 stages.
    /// 2-4 for spinning disks or network shares, 8-16 for NVMe.</summary>
    public int IoConcurrency { get; set; } = 4;

    /// <summary>Concurrent decoders for the perceptual-hash stage. CPU-bound; defaults to core count.</summary>
    public int CpuConcurrency { get; set; } = Environment.ProcessorCount;

    /// <summary>Hamming distance, out of 256 bits, at or below which two images are considered
    /// near-duplicates. Measured on test images: a re-encoded copy scores under 10, while
    /// unrelated photographs score 120 or more, so the default sits far from both.</summary>
    public int NearDuplicateThreshold { get; set; } = 30;

    /// <summary>Frames sampled per video to build its fingerprint.</summary>
    public int VideoFrameSamples { get; set; } = 5;

    /// <summary>Hamming distance across the whole video fingerprint (VideoFrameSamples x 256 bits)
    /// at or below which two videos are considered near-duplicates. The default of 150 over 5
    /// frames is 30 bits per frame, matching the image threshold's strictness.</summary>
    public int VideoNearDuplicateThreshold { get; set; } = 150;

    /// <summary>Frame-sampled video fingerprinting requires ffmpeg. Exact video duplicates are
    /// detected regardless; this only controls near-duplicate video detection.</summary>
    public bool EnableVideoFingerprinting { get; set; } = true;

    /// <summary>Folder containing ffmpeg/ffprobe. Empty means "search PATH".</summary>
    public string? FfmpegDirectory { get; set; }

    /// <summary>Videos shorter than this are not fingerprinted; sampling is unreliable and the
    /// files are usually incidental clips.</summary>
    public double MinVideoDurationSeconds { get; set; } = 1.0;

    /// <summary>Upper bound on members in a single near-duplicate group. A group at this size is
    /// almost always a sign the threshold is too loose rather than a real find, so it is flagged
    /// in the UI rather than silently presented as a genuine result.</summary>
    public int MaxNearGroupSize { get; set; } = 60;

    /// <summary>Files smaller than this are ignored entirely (thumbnails, sidecars, junk).</summary>
    public long MinFileSizeBytes { get; set; } = 4 * 1024;

    /// <summary>Rows per SqlBulkCopy batch during enumeration.</summary>
    public int BulkBatchSize { get; set; } = 10_000;

    /// <summary>Directory names skipped during enumeration (case-insensitive).</summary>
    public List<string> ExcludedDirectoryNames { get; set; } = new()
    {
        ".photocleanup-quarantine", "$RECYCLE.BIN", "System Volume Information", ".git", "node_modules"
    };

    /// <summary>Extensions treated as images, i.e. eligible for EXIF + perceptual hashing.</summary>
    public HashSet<string> ImageExtensions { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif"
    };

    /// <summary>Extensions catalogued for exact-duplicate detection but never perceptually hashed.</summary>
    public HashSet<string> VideoExtensions { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".avi", ".mkv", ".m4v", ".mts", ".wmv", ".3gp"
    };

    public string ThumbnailCachePath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "PhotoCleanup", "thumbs");
}
