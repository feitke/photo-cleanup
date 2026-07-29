using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PhotoCleanup.Core.Data;

public enum ScanState : byte
{
    /// <summary>Directory entry read. No file has been opened.</summary>
    Enumerated = 0,
    /// <summary>Size prefilter proved this size is unique -> cannot be an exact duplicate.</summary>
    SizeUnique = 1,
    /// <summary>Head+tail quick hash computed.</summary>
    QuickHashed = 2,
    /// <summary>Full SHA-256 computed.</summary>
    Hashed = 3,
    /// <summary>Deliberately not read (cloud placeholder under Skip policy, or excluded).</summary>
    Skipped = 4,
    /// <summary>Read failed (locked, permission denied, I/O error). Message in ScanError.</summary>
    Error = 5
}

public enum GroupType : byte
{
    /// <summary>Byte-identical: same SHA-256. Safe to auto-elect a keeper.</summary>
    Exact = 0,
    /// <summary>Visually similar: perceptual hash within threshold. Manual review only.</summary>
    Near = 1,
    /// <summary>Similar filenames but different content. Lowest confidence. Manual review only.</summary>
    Name = 2,
    /// <summary>Visually similar video: sampled-frame fingerprints within threshold. Manual review only.</summary>
    NearVideo = 3
}

public enum ActionType : byte
{
    Quarantine = 0,
    Restore = 1,
    Purge = 2
}

public class Root
{
    public int RootId { get; set; }
    [MaxLength(1000)] public string Path { get; set; } = "";
    public DateTime AddedUtc { get; set; }
    public DateTime? LastScanUtc { get; set; }
    public ICollection<FileRecord> Files { get; set; } = new List<FileRecord>();
}

public class FileRecord
{
    public long FileId { get; set; }
    public int RootId { get; set; }
    public Root? Root { get; set; }

    /// <summary>Path relative to the root, using the platform separator.</summary>
    [MaxLength(2000)] public string RelativePath { get; set; } = "";

    /// <summary>SHA-256 of the lowercased relative path. Indexed instead of RelativePath itself,
    /// because SQL Server caps index keys at 1700 bytes and paths can exceed that.</summary>
    [MaxLength(32)] public byte[] PathHash { get; set; } = [];

    [MaxLength(400)] public string FileName { get; set; } = "";
    [MaxLength(32)] public string Extension { get; set; } = "";

    /// <summary>FileName with copy-suffixes and extension stripped, lowercased. Drives name matching.</summary>
    [MaxLength(400)] public string NameKey { get; set; } = "";

    public long SizeBytes { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime ModifiedUtc { get; set; }

    /// <summary>Cloud-only placeholder (OneDrive Files On-Demand). Reading it forces a download.</summary>
    public bool IsPlaceholder { get; set; }
    public bool IsReadOnly { get; set; }
    public bool IsImage { get; set; }
    public bool IsVideo { get; set; }

    /// <summary>Truncated SHA-256 over first 64 KB + last 64 KB + size. Cheap collision filter.</summary>
    [MaxLength(16)] public byte[]? QuickHash { get; set; }
    [MaxLength(32)] public byte[]? Sha256 { get; set; }

    /// <summary>256-bit DCT perceptual hash, big-endian. Null for non-images, undecodable files,
    /// and images with no structure at all.</summary>
    [MaxLength(32)] public byte[]? PHash { get; set; }

    /// <summary>Concatenated per-frame perceptual hashes for video: 256 bits per sampled frame,
    /// big-endian, in timeline order. Null when the file is not video or ffmpeg is absent.</summary>
    [MaxLength(400)] public byte[]? VideoFingerprint { get; set; }

    public ScanState ScanState { get; set; }
    [MaxLength(400)] public string? ScanError { get; set; }

    public DateTime LastSeenUtc { get; set; }
    /// <summary>Set when a rescan no longer finds the file on disk.</summary>
    public bool IsMissing { get; set; }
    /// <summary>Set once the file has been moved to quarantine. Excluded from all grouping.</summary>
    public bool IsQuarantined { get; set; }

    public ImageMeta? ImageMeta { get; set; }
    public VideoMeta? VideoMeta { get; set; }

    [NotMapped] public string FullPath => System.IO.Path.Combine(Root?.Path ?? "", RelativePath);
}

public class ImageMeta
{
    public long FileId { get; set; }
    public FileRecord? File { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime? DateTakenUtc { get; set; }
    [MaxLength(100)] public string? CameraMake { get; set; }
    [MaxLength(100)] public string? CameraModel { get; set; }
    public int Orientation { get; set; }
}

public class VideoMeta
{
    public long FileId { get; set; }
    public FileRecord? File { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double DurationSeconds { get; set; }
    public long Bitrate { get; set; }
    [MaxLength(60)] public string? Codec { get; set; }
    public double FrameRate { get; set; }
    public DateTime? RecordedUtc { get; set; }
}

public class DupGroup
{
    public long GroupId { get; set; }
    public GroupType GroupType { get; set; }
    public int MemberCount { get; set; }
    /// <summary>Total bytes of all non-keeper members: the space recoverable from this group.</summary>
    public long WastedBytes { get; set; }
    public DateTime CreatedUtc { get; set; }
    /// <summary>Set when the user has reviewed this group and approved it for cleanup. Approval
    /// only queues the group into the plan; nothing is moved until the plan itself is confirmed.</summary>
    public DateTime? ApprovedUtc { get; set; }
    public DateTime? ResolvedUtc { get; set; }
    /// <summary>SHA-256 for exact groups, pHash for near groups, NameKey for name groups. Display only.</summary>
    [MaxLength(200)] public string? GroupKey { get; set; }
    public ICollection<DupMember> Members { get; set; } = new List<DupMember>();
}

public class DupMember
{
    public long GroupId { get; set; }
    public DupGroup? Group { get; set; }
    public long FileId { get; set; }
    public FileRecord? File { get; set; }
    /// <summary>Exactly one member per group carries this. Enforced by DeletePlanValidator.</summary>
    public bool IsKeeper { get; set; }
    /// <summary>Hamming distance from the keeper, for near groups. 0 for exact groups.</summary>
    public byte Distance { get; set; }
    [MaxLength(200)] public string? KeeperReason { get; set; }
}

public class ActionRecord
{
    public long ActionId { get; set; }
    public long FileId { get; set; }
    public FileRecord? File { get; set; }
    public ActionType ActionType { get; set; }
    [MaxLength(2000)] public string OriginalPath { get; set; } = "";
    [MaxLength(2000)] public string? QuarantinePath { get; set; }
    public long SizeBytes { get; set; }
    /// <summary>Hash verified immediately before the move. Proves what was removed and enables
    /// a byte-identity check on restore.</summary>
    [MaxLength(32)] public byte[]? Sha256AtAction { get; set; }
    public DateTime PerformedUtc { get; set; }
    public DateTime? RestoredUtc { get; set; }
    public DateTime? PurgedUtc { get; set; }
    [MaxLength(400)] public string? Note { get; set; }
}
