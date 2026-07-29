using PhotoCleanup.Core.Hashing;
using PhotoCleanup.Core.Util;

namespace PhotoCleanup.Core.Video;

/// <summary>
/// Builds a perceptual fingerprint for a video by sampling frames at fixed fractions of its
/// duration and dHashing each one, producing one 64-bit block per sample.
///
/// Sampling by fraction rather than by absolute time is what makes this robust to the things that
/// actually differ between duplicate videos: resolution, bitrate, container, and frame rate all
/// change, but the same moment still sits at the same fraction of the runtime.
///
/// Known limitation: a trimmed video shifts every sample, so trimmed copies are not detected. That
/// is a deliberate trade - the alternative (dense sampling with sequence alignment) costs orders of
/// magnitude more decode time across a multi-terabyte library.
///
/// ffmpeg is asked for raw 32x32 greyscale directly, so no image decoder is involved at all: the
/// 1024 bytes coming back over the pipe feed straight into the same DCT perceptual hash used for
/// stills, which keeps image and video fingerprints directly comparable in construction.
/// </summary>
public sealed class VideoFingerprinter(FfmpegLocator locator)
{
    private const int Size = 32;

    /// <summary>64-bit words per sampled frame.</summary>
    public const int WordsPerFrame = PerceptualHash.Bits / 64;

    /// <summary>Fractions of the runtime to sample. The extremes are avoided because videos so
    /// often open on black and end on a fade.</summary>
    public static readonly double[] DefaultSamplePoints = [0.10, 0.30, 0.50, 0.70, 0.90];

    public async Task<ulong[]?> ComputeAsync(
        string path, double durationSeconds, double[]? samplePoints = null, CancellationToken ct = default)
    {
        if (locator.FfmpegPath is null) return null;
        if (durationSeconds <= 0) return null;

        var points = samplePoints ?? DefaultSamplePoints;
        var blocks = new List<ulong>(points.Length * WordsPerFrame);

        foreach (var fraction in points)
        {
            ct.ThrowIfCancellationRequested();
            var timestamp = durationSeconds * fraction;
            var frame = await ExtractGreyFrameAsync(path, timestamp, ct);
            if (frame is null) return null;

            var grey = new float[Size * Size];
            for (var i = 0; i < grey.Length; i++) grey[i] = frame[i];

            // A flat frame (an all-black intro) yields no hash. If any sample is structureless the
            // whole fingerprint is untrustworthy, so the video is left out of matching entirely
            // rather than being matched on the frames that happened to work.
            var hash = PerceptualHash.FromGreyscale(grey);
            if (hash is null) return null;

            blocks.AddRange(hash);
        }

        return blocks.Count == 0 ? null : blocks.ToArray();
    }

    private async Task<byte[]?> ExtractGreyFrameAsync(string path, double timestamp, CancellationToken ct)
    {
        // -ss before -i is an input seek: ffmpeg jumps to the nearest keyframe instead of decoding
        // from the start, which is the difference between milliseconds and minutes on a long file.
        var args =
            $"-v error -nostdin -ss {timestamp.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} " +
            $"-i \"{LongPath.Prefix(path)}\" -frames:v 1 -vf scale={Size}:{Size} -pix_fmt gray -f rawvideo -";

        var (exit, stdout, _) = await FfmpegLocator.RunAsync(locator.FfmpegPath!, args, 30_000, ct);
        return exit == 0 && stdout.Length >= Size * Size ? stdout : null;
    }

    public static byte[] ToBytes(ulong[] fingerprint) => PerceptualHash.ToBytes(fingerprint);

    public static ulong[] FromBytes(byte[] bytes) => PerceptualHash.FromBytes(bytes);
}
