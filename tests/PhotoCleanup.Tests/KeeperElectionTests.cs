using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Safety;
using Xunit;

namespace PhotoCleanup.Tests;

public class KeeperElectionTests
{
    private static KeeperCandidate C(
        long id, string path, DateTime? taken = null, DateTime? created = null,
        long pixels = 0, long size = 1000, double duration = 0) =>
        new(id, path, Path.GetFileName(path), size,
            created ?? new DateTime(2020, 1, 1), new DateTime(2020, 1, 1),
            taken, pixels, false, true) { DurationSeconds = duration };

    [Fact]
    public void Exact_group_prefers_the_oldest_capture_date()
    {
        var older = C(1, "b.jpg", taken: new DateTime(2015, 6, 1));
        var newer = C(2, "a.jpg", taken: new DateTime(2019, 6, 1));

        var result = KeeperElection.Elect([newer, older], GroupType.Exact);

        Assert.Equal(1, result.FileId);
        Assert.Contains("capture date", result.Reason);
    }

    [Fact]
    public void Exact_group_falls_back_to_the_shallowest_folder()
    {
        var shallow = C(1, "photo.jpg");
        var deep = C(2, @"2020\trip\backup\photo.jpg");

        var result = KeeperElection.Elect([deep, shallow], GroupType.Exact);

        Assert.Equal(1, result.FileId);
    }

    [Fact]
    public void Exact_group_prefers_a_name_without_a_copy_suffix()
    {
        var original = C(1, "photo.jpg");
        var copy = C(2, "photo (1).jpg");

        var result = KeeperElection.Elect([copy, original], GroupType.Exact);

        Assert.Equal(1, result.FileId);
    }

    [Fact]
    public void Near_group_keeps_the_highest_resolution_not_the_oldest()
    {
        // The downscaled export is often the older file on disk. Keeping it would silently
        // discard the full-resolution original, so quality has to win here.
        var downscaled = C(1, "small.jpg", taken: new DateTime(2015, 1, 1), pixels: 1_000_000, size: 200_000);
        var original = C(2, "large.jpg", taken: new DateTime(2019, 1, 1), pixels: 24_000_000, size: 8_000_000);

        var result = KeeperElection.Elect([downscaled, original], GroupType.Near);

        Assert.Equal(2, result.FileId);
        Assert.Contains("resolution", result.Reason);
    }

    [Fact]
    public void Near_video_group_prefers_the_longer_runtime_at_equal_resolution()
    {
        var trimmed = C(1, "clip_short.mp4", pixels: 2_073_600, size: 40_000_000, duration: 30);
        var full = C(2, "clip.mp4", pixels: 2_073_600, size: 90_000_000, duration: 75);

        var result = KeeperElection.Elect([trimmed, full], GroupType.NearVideo);

        Assert.Equal(2, result.FileId);
        Assert.Contains("runtime", result.Reason);
    }

    [Fact]
    public void Never_elects_an_unverifiable_file_when_a_verifiable_one_exists()
    {
        var placeholder = new KeeperCandidate(1, "cloud.jpg", "cloud.jpg", 1000,
            new DateTime(2000, 1, 1), new DateTime(2000, 1, 1), new DateTime(2000, 1, 1),
            0, IsPlaceholder: true, HasSha256: false);
        var local = C(2, "local.jpg", taken: new DateTime(2020, 1, 1));

        // The placeholder is older on every provenance rule, but it was never read.
        var result = KeeperElection.Elect([placeholder, local], GroupType.Exact);

        Assert.Equal(2, result.FileId);
    }

    [Fact]
    public void Election_is_deterministic_regardless_of_input_order()
    {
        var a = C(1, "a.jpg", taken: new DateTime(2018, 1, 1));
        var b = C(2, "b.jpg", taken: new DateTime(2018, 1, 1));
        var c = C(3, "c.jpg", taken: new DateTime(2018, 1, 1));

        var forward = KeeperElection.Elect([a, b, c], GroupType.Exact).FileId;
        var reverse = KeeperElection.Elect([c, b, a], GroupType.Exact).FileId;

        Assert.Equal(forward, reverse);
    }
}
