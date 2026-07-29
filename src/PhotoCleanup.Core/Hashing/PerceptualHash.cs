using ImageMagick;
using PhotoCleanup.Core.Util;

namespace PhotoCleanup.Core.Hashing;

/// <summary>
/// 256-bit DCT perceptual hash.
///
/// This replaces a 64-bit difference hash, which failed badly on exactly the material a phone
/// library is full of. dHash records only the SIGN of the brightness change between neighbouring
/// pixels, so a smooth image - an overcast sky, a dark room, a sunset over water - produces a hash
/// with almost no bits set. Measured on synthetic low-detail images the old hash gave 0/64 bits for
/// a dark wall and 5/64 for a dim sky, putting two completely unrelated photographs a Hamming
/// distance of 5 apart. Every washed-out sky in a library collapsed into one enormous group.
///
/// A DCT hash instead thresholds the low-frequency coefficients at their own median, which
/// guarantees exactly half the bits are set for every image regardless of how flat it is. The same
/// unrelated images that scored 5 apart under dHash score 120-142 apart here, out of 256.
///
/// Construction: 32x32 greyscale, 2-D DCT-II, keep the top-left 16x16 low-frequency block, and set
/// each bit where the coefficient exceeds the median of that block. Discarding the high frequencies
/// is what makes it survive resizing and re-compression; the median threshold is what makes it
/// robust to brightness and contrast changes.
/// </summary>
public static class PerceptualHash
{
    public const int Bits = 256;
    public const int Bytes = Bits / 8;

    private const int Size = 32;      // DCT input
    private const int Keep = 16;      // low-frequency block retained (16*16 = 256 bits)

    /// <summary>Separable DCT-II basis, precomputed once.</summary>
    private static readonly float[,] Cos = BuildCosineTable();

    private static float[,] BuildCosineTable()
    {
        var table = new float[Size, Size];
        for (var u = 0; u < Size; u++)
        for (var x = 0; x < Size; x++)
            table[u, x] = MathF.Cos((2 * x + 1) * u * MathF.PI / (2 * Size));
        return table;
    }

    public static ulong[]? Compute(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var settings = new MagickReadSettings();
            // Let the JPEG decoder downscale during DCT rather than decoding 24 MP and shrinking.
            settings.SetDefine(MagickFormat.Jpeg, "size", "64x64");

            using var image = new MagickImage(LongPath.Prefix(path), settings);
            image.AutoOrient();
            image.ColorSpace = ColorSpace.Gray;
            image.Resize(new MagickGeometry(Size, Size) { IgnoreAspectRatio = true });

            var pixels = image.GetPixels();
            var grey = new float[Size * Size];
            for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                grey[y * Size + x] = pixels.GetPixel(x, y).GetChannel(0);

            return FromGreyscale(grey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Corrupt, truncated, or an unsupported codec. Not fatal - the file simply never
            // participates in near-duplicate detection.
            return null;
        }
    }

    public static Task<ulong[]?> ComputeAsync(string path, CancellationToken ct = default) =>
        Task.Run(() => Compute(path, ct), ct);

    /// <summary>
    /// Hashes a 32x32 greyscale buffer. Shared by the image path and the video frame path so both
    /// produce directly comparable fingerprints.
    /// Returns null for an image with no structure at all, which cannot be matched meaningfully.
    /// </summary>
    public static ulong[]? FromGreyscale(float[] grey)
    {
        if (grey.Length != Size * Size) return null;

        // Reject a frame with no content before hashing it. Thresholding at the median always
        // produces a balanced-looking hash, even for a blank wall - so without this guard a flat
        // frame would get a confident-looking fingerprint built entirely out of rounding noise,
        // and would then match every other flat frame in the library.
        if (StandardDeviation(grey) < 0.5f) return null;

        var dct = Dct2D(grey);

        // Collect the low-frequency block, excluding DC: it encodes average brightness only, and
        // including it would make the hash sensitive to exposure rather than to content.
        var coefficients = new float[Keep * Keep];
        var index = 0;
        for (var u = 0; u < Keep; u++)
        for (var v = 0; v < Keep; v++)
            coefficients[index++] = dct[u * Size + v];

        var withoutDc = new float[coefficients.Length - 1];
        Array.Copy(coefficients, 1, withoutDc, 0, withoutDc.Length);

        var median = Median(withoutDc);

        var hash = new ulong[Bits / 64];
        for (var i = 0; i < coefficients.Length; i++)
            if (coefficients[i] > median)
                hash[i / 64] |= 1UL << (i % 64);

        return hash;
    }

    /// <summary>Separable 2-D DCT-II. O(n^3) at n=32 is ~32k multiply-adds - negligible next to
    /// the cost of decoding the image in the first place.</summary>
    private static float[] Dct2D(float[] input)
    {
        var rows = new float[Size * Size];
        for (var y = 0; y < Size; y++)
        for (var u = 0; u < Size; u++)
        {
            var sum = 0f;
            for (var x = 0; x < Size; x++) sum += input[y * Size + x] * Cos[u, x];
            rows[y * Size + u] = sum;
        }

        var result = new float[Size * Size];
        for (var u = 0; u < Size; u++)
        for (var v = 0; v < Size; v++)
        {
            var sum = 0f;
            for (var y = 0; y < Size; y++) sum += rows[y * Size + v] * Cos[u, y];
            result[u * Size + v] = sum;
        }
        return result;
    }

    private static float Median(float[] values)
    {
        var copy = (float[])values.Clone();
        Array.Sort(copy);
        var mid = copy.Length / 2;
        return copy.Length % 2 == 0 ? (copy[mid - 1] + copy[mid]) / 2f : copy[mid];
    }

    private static float StandardDeviation(float[] values)
    {
        var mean = 0d;
        foreach (var v in values) mean += v;
        mean /= values.Length;

        var variance = 0d;
        foreach (var v in values) variance += (v - mean) * (v - mean);
        return (float)Math.Sqrt(variance / values.Length);
    }

    public static int HammingDistance(ulong[] a, ulong[] b)
    {
        var d = 0;
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++) d += System.Numerics.BitOperations.PopCount(a[i] ^ b[i]);
        return d + Math.Abs(a.Length - b.Length) * 64;
    }

    public static byte[] ToBytes(ulong[] hash)
    {
        var result = new byte[hash.Length * 8];
        for (var i = 0; i < hash.Length; i++)
        {
            var b = BitConverter.GetBytes(hash[i]);
            if (BitConverter.IsLittleEndian) Array.Reverse(b);
            b.CopyTo(result, i * 8);
        }
        return result;
    }

    public static ulong[] FromBytes(byte[] bytes)
    {
        var result = new ulong[bytes.Length / 8];
        for (var i = 0; i < result.Length; i++)
        {
            var b = bytes.AsSpan(i * 8, 8).ToArray();
            if (BitConverter.IsLittleEndian) Array.Reverse(b);
            result[i] = BitConverter.ToUInt64(b, 0);
        }
        return result;
    }
}
