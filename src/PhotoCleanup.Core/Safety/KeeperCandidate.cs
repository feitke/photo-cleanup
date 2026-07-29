using PhotoCleanup.Core.Data;

namespace PhotoCleanup.Core.Safety;

/// <summary>Flattened view of a group member, carrying only what keeper election needs.</summary>
public sealed record KeeperCandidate(
    long FileId,
    string RelativePath,
    string FileName,
    long SizeBytes,
    DateTime CreatedUtc,
    DateTime ModifiedUtc,
    DateTime? DateTakenUtc,
    long PixelCount,
    bool IsPlaceholder,
    bool HasSha256)
{
    /// <summary>Duration in seconds for video, 0 otherwise. A longer runtime means the file is the
    /// full clip rather than a trimmed share copy, so it breaks ties after resolution.</summary>
    public double DurationSeconds { get; init; }

    public static KeeperCandidate From(FileRecord f) => new(
        f.FileId, f.RelativePath, f.FileName, f.SizeBytes, f.CreatedUtc, f.ModifiedUtc,
        // Capture date: EXIF for stills, container creation_time for video.
        f.ImageMeta?.DateTakenUtc ?? f.VideoMeta?.RecordedUtc,
        // Pixel count: still dimensions, or video frame dimensions.
        f.ImageMeta is not null
            ? (long)f.ImageMeta.Width * f.ImageMeta.Height
            : (long)(f.VideoMeta?.Width ?? 0) * (f.VideoMeta?.Height ?? 0),
        f.IsPlaceholder,
        f.Sha256 is { Length: > 0 })
    {
        DurationSeconds = f.VideoMeta?.DurationSeconds ?? 0
    };
}
