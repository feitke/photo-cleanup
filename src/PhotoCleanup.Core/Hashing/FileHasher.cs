using System.Security.Cryptography;
using PhotoCleanup.Core.Util;

namespace PhotoCleanup.Core.Hashing;

/// <summary>
/// Stages 3 and 4 of the pipeline.
///
/// The quick hash reads 64 KB from each end of the file plus its length. Two seeks instead of a full
/// read. Any two byte-identical files necessarily share a quick hash, so it can only produce false
/// positives, never false negatives - which is exactly what a prefilter needs.
///
/// Full SHA-256 then runs only on files that survived the quick hash, so the expensive whole-file
/// read is confined to a small fraction of the library.
/// </summary>
public static class FileHasher
{
    public const int WindowBytes = 64 * 1024;
    private const int StreamBufferBytes = 1024 * 1024;

    public static async Task<byte[]> ComputeQuickHashAsync(string path, long size, CancellationToken ct)
    {
        await using var fs = OpenRead(path);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        sha.AppendData(BitConverter.GetBytes(size));

        var buffer = new byte[WindowBytes];

        var headLen = (int)Math.Min(WindowBytes, size);
        await ReadExactAsync(fs, buffer.AsMemory(0, headLen), ct);
        sha.AppendData(buffer, 0, headLen);

        if (size > WindowBytes)
        {
            var tailStart = Math.Max(WindowBytes, size - WindowBytes);
            var tailLen = (int)(size - tailStart);
            fs.Seek(tailStart, SeekOrigin.Begin);
            await ReadExactAsync(fs, buffer.AsMemory(0, tailLen), ct);
            sha.AppendData(buffer, 0, tailLen);
        }

        // 16 bytes is ample for a prefilter; halves the index size versus a full digest.
        return sha.GetCurrentHash().AsSpan(0, 16).ToArray();
    }

    public static async Task<byte[]> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var fs = OpenRead(path);
        return await SHA256.HashDataAsync(fs, ct);
    }

    private static FileStream OpenRead(string path) =>
        new(LongPath.Prefix(path), new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            // Share.ReadWrite: another process holding the file open must not fail the scan.
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = StreamBufferBytes,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });

    private static async Task ReadExactAsync(Stream s, Memory<byte> buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await s.ReadAsync(buffer[total..], ct);
            if (read == 0) break;
            total += read;
        }
    }
}
