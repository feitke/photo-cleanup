using System.IO.Enumeration;
using Microsoft.Extensions.Logging;
using PhotoCleanup.Core.Options;

namespace PhotoCleanup.Core.Scanning;

/// <summary>
/// Stage 1 of the pipeline: walk the tree reading directory entries only.
/// No file is opened, so this cannot hydrate a cloud placeholder and cannot be slow because of I/O
/// on file contents. Expect minutes for a multi-terabyte library, not hours.
/// </summary>
public sealed class FileSystemScanner(PhotoCleanupOptions options, ILogger<FileSystemScanner> logger)
{
    public IEnumerable<ScannedFile> Enumerate(string rootPath, CancellationToken ct = default)
    {
        var excluded = new HashSet<string>(options.ExcludedDirectoryNames, StringComparer.OrdinalIgnoreCase);

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            // Skip system/hidden clutter. Offline is deliberately NOT listed: cloud placeholders
            // carry FILE_ATTRIBUTE_OFFLINE and we want to catalogue them, just never read them.
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden,
            MatchType = MatchType.Simple
        };

        var rootFull = Path.GetFullPath(rootPath);
        var basePath = LongPathOrSelf(rootFull);

        var enumerable = new FileSystemEnumerable<ScannedFile?>(
            basePath,
            (ref FileSystemEntry entry) =>
            {
                var full = entry.ToFullPath();
                var name = entry.FileName.ToString();
                var ext = Path.GetExtension(name);
                var rel = Path.GetRelativePath(rootFull, StripLongPathPrefix(full));

                return new ScannedFile(
                    FullPath: StripLongPathPrefix(full),
                    RelativePath: rel,
                    FileName: name,
                    Extension: ext,
                    SizeBytes: entry.Length,
                    CreatedUtc: entry.CreationTimeUtc.UtcDateTime,
                    ModifiedUtc: entry.LastWriteTimeUtc.UtcDateTime,
                    IsPlaceholder: PlaceholderDetector.IsPlaceholder(entry.Attributes),
                    IsReadOnly: entry.Attributes.HasFlag(FileAttributes.ReadOnly));
            },
            enumerationOptions)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                !entry.IsDirectory && entry.Length >= options.MinFileSizeBytes,

            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                !excluded.Contains(entry.FileName.ToString())
        };

        foreach (var f in enumerable)
        {
            ct.ThrowIfCancellationRequested();
            if (f is not null) yield return f;
        }

        logger.LogInformation("Enumeration of {Root} complete", rootFull);
    }

    private static string LongPathOrSelf(string p) => Util.LongPath.Prefix(p);

    private static string StripLongPathPrefix(string p)
    {
        if (p.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\" + p[7..];
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) return p[4..];
        return p;
    }
}
