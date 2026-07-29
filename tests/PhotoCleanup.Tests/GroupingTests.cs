using PhotoCleanup.Core.Grouping;
using PhotoCleanup.Core.Hashing;
using PhotoCleanup.Core.Video;
using Xunit;

namespace PhotoCleanup.Tests;

public class BkTreeTests
{
    [Fact]
    public void Finds_every_neighbour_within_the_threshold()
    {
        var tree = new BkTree();
        tree.Add(0b0000UL, 1);
        tree.Add(0b0001UL, 2);   // distance 1
        tree.Add(0b0111UL, 3);   // distance 3
        tree.Add(ulong.MaxValue, 4); // distance 64

        var hits = tree.Search(0UL, 3).Select(h => h.Id).OrderBy(x => x).ToList();

        Assert.Equal([1L, 2L, 3L], hits);
    }

    [Fact]
    public void Agrees_with_brute_force_over_random_data()
    {
        var rng = new Random(42);
        var items = Enumerable.Range(0, 500)
            .Select(i => ((long)i, (ulong)rng.NextInt64()))
            .ToList();

        var tree = new BkTree();
        foreach (var (id, hash) in items) tree.Add(hash, id);

        var probe = items[7].Item2;
        const int threshold = 12;

        var expected = items
            .Where(x => System.Numerics.BitOperations.PopCount(x.Item2 ^ probe) <= threshold)
            .Select(x => x.Item1).OrderBy(x => x).ToList();

        var actual = tree.Search(probe, threshold).Select(h => h.Id).OrderBy(x => x).ToList();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Handles_duplicate_hashes_at_distance_zero()
    {
        var tree = new BkTree();
        tree.Add(123UL, 1);
        tree.Add(123UL, 2);
        tree.Add(123UL, 3);

        Assert.Equal(3, tree.Search(123UL, 0).Count);
    }

    [Fact]
    public void Multi_block_distance_is_the_sum_across_blocks()
    {
        ulong[] a = [0b0000, 0b0000];
        ulong[] b = [0b0011, 0b0001];

        Assert.Equal(3, BkTree.Distance(a, b));
    }
}

public class NearDuplicateFinderTests
{
    [Fact]
    public void Groups_only_items_within_the_threshold_of_the_seed()
    {
        // Non-zero values on purpose: an all-zero fingerprint is treated as degenerate and dropped.
        var entries = new[]
        {
            new FingerprintEntry(1, [0b0000_1111UL]),
            new FingerprintEntry(2, [0b0000_1100UL]),     // distance 2 from the seed
            new FingerprintEntry(3, [0xFFFF_FFFF_FFFFUL]) // far away
        };

        var clusters = NearDuplicateFinder.Cluster(entries, threshold: 4);

        var cluster = Assert.Single(clusters);
        Assert.Equal([1L, 2L], cluster.Members.Select(m => m.FileId).OrderBy(x => x));
    }

    [Fact]
    public void Excludes_degenerate_all_zero_fingerprints()
    {
        // Solid-colour frames all hash to zero. Treating them as duplicates of each other would
        // produce one meaningless group containing every blank image in the library.
        var entries = Enumerable.Range(1, 50).Select(i => new FingerprintEntry(i, [0UL]));

        Assert.Empty(NearDuplicateFinder.Cluster(entries, threshold: 10));
    }

    [Fact]
    public void Does_not_chain_transitively_across_the_threshold()
    {
        // A~B (distance 4) and B~C (distance 4), but A and C are 8 apart. Seed-anchored
        // clustering must not chain them into one group.
        var entries = new[]
        {
            new FingerprintEntry(1, [0x0000_0000_0000_00FFUL]), // bits 0-7
            new FingerprintEntry(2, [0x0000_0000_0000_03FCUL]), // bits 2-9
            new FingerprintEntry(3, [0x0000_0000_0000_0FF0UL])  // bits 4-11
        };

        Assert.Equal(4, BkTree.Distance([0x00FFUL], [0x03FCUL]));
        Assert.Equal(4, BkTree.Distance([0x03FCUL], [0x0FF0UL]));
        Assert.Equal(8, BkTree.Distance([0x00FFUL], [0x0FF0UL]));

        var clusters = NearDuplicateFinder.Cluster(entries, threshold: 4);

        // The seed (1) pulls in 2, leaving 3 in no group at all - rather than all three merging.
        var cluster = Assert.Single(clusters);
        Assert.Equal([1L, 2L], cluster.Members.Select(m => m.FileId).OrderBy(x => x));
    }
}

public class NameNormalizerTests
{
    [Theory]
    [InlineData("IMG_1234.jpg", "img_1234")]
    [InlineData("IMG_1234 (1).jpg", "img_1234")]
    [InlineData("IMG_1234 (12).jpg", "img_1234")]
    [InlineData("IMG_1234 - Copy.jpg", "img_1234")]
    [InlineData("IMG_1234 - Copy (2).jpg", "img_1234")]
    [InlineData("photo copy.png", "photo")]
    [InlineData("photo-copy.png", "photo")]
    public void Strips_known_copy_suffixes(string input, string expected)
        => Assert.Equal(expected, NameNormalizer.ToKey(input));

    [Theory]
    [InlineData("IMG_1234.jpg")]
    [InlineData("DSC-0042.jpg")]
    [InlineData("2019-08-14.jpg")]
    public void Leaves_real_camera_filenames_alone(string input)
    {
        // Stripping a bare trailing "_1" or "-42" would collapse unrelated camera files together.
        Assert.Equal(Path.GetFileNameWithoutExtension(input).ToLowerInvariant(),
                     NameNormalizer.ToKey(input));
    }
}

public class PerceptualHashTests
{
    private const int N = 32;

    /// <summary>Builds a 32x32 greyscale buffer from a function of position.</summary>
    private static float[] Image(Func<int, int, float> f)
    {
        var g = new float[N * N];
        for (var y = 0; y < N; y++)
        for (var x = 0; x < N; x++)
            g[y * N + x] = f(x, y);
        return g;
    }

    /// <summary>A near-uniform frame with a faint top-to-bottom tilt and a little sensor noise -
    /// an overcast sky, a dark room, a blown-out window. Phone libraries are full of these.</summary>
    private static float[] LowDetail(int seed, float baseLevel, float tilt)
    {
        var rng = new Random(seed);
        return Image((_, y) => baseLevel + tilt * y / N + (float)(rng.NextDouble() * 4 - 2));
    }

    [Fact]
    public void Produces_a_256_bit_hash()
    {
        var hash = PerceptualHash.FromGreyscale(LowDetail(1, 120, -40));
        Assert.NotNull(hash);
        Assert.Equal(PerceptualHash.Bits / 64, hash!.Length);
        Assert.Equal(32, PerceptualHash.ToBytes(hash).Length);
    }

    [Fact]
    public void Sets_close_to_half_the_bits_regardless_of_how_flat_the_image_is()
    {
        // This is the property that fixes the original bug. A difference hash gave a dark wall
        // 0 bits out of 64 and a dim sky 5, so unrelated photographs sat a distance of 5 apart
        // and every washed-out sky in a library collapsed into one group. Thresholding the DCT
        // coefficients at their own median guarantees a balanced hash for any image.
        foreach (var (level, tilt) in new[] { (200f, -12f), (185f, -18f), (38f, 9f), (55f, -14f) })
        {
            var hash = PerceptualHash.FromGreyscale(LowDetail(7, level, tilt));
            Assert.NotNull(hash);

            var bitsSet = hash!.Sum(w => System.Numerics.BitOperations.PopCount(w));
            Assert.InRange(bitsSet, 100, 156);   // 128 +/- 28 out of 256
        }
    }

    [Fact]
    public void Unrelated_low_detail_images_are_far_apart()
    {
        // The exact failure the user hit: sunsets, skies and dark interiors matching each other.
        var skies = new[]
        {
            LowDetail(1, 200, -12), LowDetail(2, 185, -18),
            LowDetail(3, 38, 9),    LowDetail(4, 55, -14)
        }.Select(PerceptualHash.FromGreyscale).ToList();

        Assert.All(skies, Assert.NotNull);

        for (var i = 0; i < skies.Count; i++)
        for (var j = i + 1; j < skies.Count; j++)
        {
            var d = PerceptualHash.HammingDistance(skies[i]!, skies[j]!);
            Assert.True(d > 60,
                $"Unrelated images {i} and {j} scored {d}; they must not fall near the " +
                "default threshold of 30.");
        }
    }

    [Fact]
    public void A_brightened_rescaled_copy_still_matches_the_original()
    {
        var original = Image((x, y) => 40 + 150 * MathF.Sin(x / 5f) * MathF.Cos(y / 7f) + y * 2);
        // Same content, exposure lifted and contrast reduced - a re-compressed share copy.
        var copy = original.Select(v => v * 0.85f + 20f).ToArray();

        var a = PerceptualHash.FromGreyscale(original);
        var b = PerceptualHash.FromGreyscale(copy);

        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.True(PerceptualHash.HammingDistance(a!, b!) <= 30,
            "A brightness/contrast change must not push a true duplicate past the threshold.");
    }

    [Fact]
    public void A_featureless_frame_produces_no_hash_at_all()
    {
        // A perfectly flat frame carries no information; hashing it would invent structure and
        // match it against every other flat frame in the library.
        Assert.Null(PerceptualHash.FromGreyscale(Image((_, _) => 128f)));
    }

    [Fact]
    public void Survives_a_byte_round_trip()
    {
        var hash = PerceptualHash.FromGreyscale(LowDetail(5, 90, 30))!;
        Assert.Equal(hash, PerceptualHash.FromBytes(PerceptualHash.ToBytes(hash)));
    }

    [Fact]
    public void Video_fingerprint_is_32_bytes_per_sampled_frame()
    {
        ulong[] fingerprint = new ulong[VideoFingerprinter.WordsPerFrame * 5];
        Assert.Equal(160, VideoFingerprinter.ToBytes(fingerprint).Length);
        Assert.Equal(fingerprint, VideoFingerprinter.FromBytes(VideoFingerprinter.ToBytes(fingerprint)));
    }
}
