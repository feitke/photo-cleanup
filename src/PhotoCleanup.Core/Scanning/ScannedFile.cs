namespace PhotoCleanup.Core.Scanning;

public sealed record ScannedFile(
    string FullPath,
    string RelativePath,
    string FileName,
    string Extension,
    long SizeBytes,
    DateTime CreatedUtc,
    DateTime ModifiedUtc,
    bool IsPlaceholder,
    bool IsReadOnly);
