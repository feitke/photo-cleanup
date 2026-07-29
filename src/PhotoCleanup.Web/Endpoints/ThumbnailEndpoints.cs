using ImageMagick;
using Microsoft.EntityFrameworkCore;
using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Options;
using PhotoCleanup.Core.Util;
using PhotoCleanup.Core.Video;

namespace PhotoCleanup.Web.Endpoints;

/// <summary>
/// Serves review thumbnails. Two rules matter here:
///
///   1. A cloud placeholder is NEVER decoded. Browsing the review UI must not be able to trigger a
///      download of the library; those tiles get a badge instead of a picture.
///   2. Thumbnails are cached to disk. Re-decoding a 24 MP file every time a page re-renders would
///      make the UI unusable.
/// </summary>
public static class ThumbnailEndpoints
{
    public static void MapThumbnails(this WebApplication app)
    {
        app.MapGet("/thumb/{fileId:long}", async (
            long fileId,
            int? w,
            IDbContextFactory<PhotoCleanupDbContext> dbFactory,
            PhotoCleanupOptions options,
            CancellationToken ct) =>
        {
            var width = Math.Clamp(w ?? 320, 64, 1600);

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var file = await db.Files.AsNoTracking().Include(f => f.Root)
                .FirstOrDefaultAsync(f => f.FileId == fileId, ct);

            if (file?.Root is null) return Results.NotFound();

            // Rule 1: never hydrate from the UI.
            if (file.IsPlaceholder) return Results.NoContent();

            var source = Path.Combine(file.Root.Path, file.RelativePath);
            if (!File.Exists(LongPath.Prefix(source))) return Results.NotFound();

            Directory.CreateDirectory(options.ThumbnailCachePath);
            var cachePath = Path.Combine(options.ThumbnailCachePath, $"{fileId}_{width}.jpg");

            if (!File.Exists(cachePath))
            {
                try
                {
                    var bytes = file.IsVideo
                        ? await RenderVideoPosterAsync(source, width, options, ct)
                        : RenderImage(source, width);

                    if (bytes is null) return Results.NoContent();
                    await File.WriteAllBytesAsync(cachePath, bytes, ct);
                }
                catch
                {
                    return Results.NoContent();
                }
            }

            return Results.File(cachePath, "image/jpeg");
        });
    }

    private static byte[] RenderImage(string source, int width)
    {
        var settings = new MagickReadSettings();
        // Ask the JPEG decoder for a scaled-down DCT rather than decoding full resolution first.
        settings.SetDefine(MagickFormat.Jpeg, "size", $"{width * 2}x{width * 2}");

        using var image = new MagickImage(LongPath.Prefix(source), settings);
        image.AutoOrient();
        image.Resize(new MagickGeometry((uint)width, 0));
        image.Strip();
        image.Quality = 82;
        image.Format = MagickFormat.Jpeg;
        return image.ToByteArray();
    }

    private static async Task<byte[]?> RenderVideoPosterAsync(
        string source, int width, PhotoCleanupOptions options, CancellationToken ct)
    {
        var locator = new FfmpegLocator(options.FfmpegDirectory);
        if (locator.FfmpegPath is null) return null;

        var probe = new VideoProbe(locator);
        var info = await probe.ProbeAsync(source, ct);

        // Sample a little way in - the first frame of a video is very often black.
        var at = info is { DurationSeconds: > 0 } ? info.DurationSeconds * 0.15 : 0;

        var args = $"-v error -nostdin -ss {at.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} " +
                   $"-i \"{LongPath.Prefix(source)}\" -frames:v 1 -vf scale={width}:-1 -f image2 -vcodec mjpeg -";

        var (exit, stdout, _) = await FfmpegLocator.RunAsync(locator.FfmpegPath, args, 30_000, ct);
        return exit == 0 && stdout.Length > 0 ? stdout : null;
    }
}
