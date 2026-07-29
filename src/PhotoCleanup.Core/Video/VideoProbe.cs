using System.Globalization;
using System.Text.Json;
using PhotoCleanup.Core.Util;

namespace PhotoCleanup.Core.Video;

public sealed record VideoInfo(
    int Width, int Height, double DurationSeconds, long Bitrate,
    string? Codec, double FrameRate, DateTime? RecordedUtc);

/// <summary>
/// Reads video stream properties with ffprobe. Needed for two reasons: duration drives where the
/// fingerprint samples frames, and resolution/bitrate decide which member of a near-duplicate group
/// is the original rather than a re-encoded share copy.
/// </summary>
public sealed class VideoProbe(FfmpegLocator locator)
{
    public async Task<VideoInfo?> ProbeAsync(string path, CancellationToken ct = default)
    {
        if (locator.FfprobePath is null) return null;

        var args = "-v error -select_streams v:0 " +
                   "-show_entries stream=width,height,duration,bit_rate,codec_name,avg_frame_rate " +
                   "-show_entries format=duration,bit_rate:format_tags=creation_time " +
                   $"-of json \"{LongPath.Prefix(path)}\"";

        var (exit, stdout, _) = await FfmpegLocator.RunAsync(locator.FfprobePath, args, 30_000, ct);
        if (exit != 0 || stdout.Length == 0) return null;

        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var rootEl = doc.RootElement;

            var stream = rootEl.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0
                ? streams[0]
                : default;

            var format = rootEl.TryGetProperty("format", out var f) ? f : default;

            var width = GetInt(stream, "width");
            var height = GetInt(stream, "height");
            var codec = GetString(stream, "codec_name");

            var duration = GetDouble(stream, "duration") ?? GetDouble(format, "duration") ?? 0;
            var bitrate = (long)(GetDouble(stream, "bit_rate") ?? GetDouble(format, "bit_rate") ?? 0);
            var fps = ParseRational(GetString(stream, "avg_frame_rate"));

            DateTime? recorded = null;
            if (format.ValueKind == JsonValueKind.Object &&
                format.TryGetProperty("tags", out var tags) &&
                tags.TryGetProperty("creation_time", out var ct2) &&
                DateTime.TryParse(ct2.GetString(), CultureInfo.InvariantCulture,
                                  DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                recorded = dt;

            return new VideoInfo(width, height, duration, bitrate, codec, fps, recorded);
        }
        catch
        {
            return null;
        }
    }

    private static int GetInt(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.Number ? v.GetInt32()
              : int.TryParse(v.GetString(), out var i) ? i : 0
            : 0;

    private static double? GetDouble(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        return double.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static string? GetString(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.GetString() : null;

    /// <summary>ffprobe reports frame rate as a rational such as "30000/1001".</summary>
    private static double ParseRational(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        var parts = s.Split('/');
        if (parts.Length != 2) return double.TryParse(s, CultureInfo.InvariantCulture, out var v) ? v : 0;
        return double.TryParse(parts[0], CultureInfo.InvariantCulture, out var n) &&
               double.TryParse(parts[1], CultureInfo.InvariantCulture, out var d) && d != 0
            ? n / d : 0;
    }
}
