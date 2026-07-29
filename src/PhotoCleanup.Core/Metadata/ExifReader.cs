using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using PhotoCleanup.Core.Util;
using Directory = MetadataExtractor.Directory;

namespace PhotoCleanup.Core.Metadata;

public sealed record ExifSummary(
    int Width, int Height, DateTime? DateTakenUtc,
    string? CameraMake, string? CameraModel, int Orientation);

/// <summary>
/// Reads EXIF without decoding pixels. Orders of magnitude cheaper than a full image load, which
/// matters because DateTaken is the primary signal for electing the original in a duplicate group.
/// </summary>
public static class ExifReader
{
    public static ExifSummary? TryRead(string path)
    {
        try
        {
            var dirs = ImageMetadataReader.ReadMetadata(LongPath.Prefix(path));

            var (w, h) = ReadDimensions(dirs);
            var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
            var subIfd = dirs.OfType<ExifSubIfdDirectory>().FirstOrDefault();

            DateTime? taken = null;
            if (subIfd?.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var dto) == true)
                taken = DateTime.SpecifyKind(dto, DateTimeKind.Utc);
            else if (subIfd?.TryGetDateTime(ExifDirectoryBase.TagDateTimeDigitized, out var dtd) == true)
                taken = DateTime.SpecifyKind(dtd, DateTimeKind.Utc);
            else if (ifd0?.TryGetDateTime(ExifDirectoryBase.TagDateTime, out var dt) == true)
                taken = DateTime.SpecifyKind(dt, DateTimeKind.Utc);

            var orientation = 1;
            if (ifd0?.TryGetInt32(ExifDirectoryBase.TagOrientation, out var o) == true) orientation = o;

            return new ExifSummary(
                w, h, taken,
                Trim(ifd0?.GetDescription(ExifDirectoryBase.TagMake)),
                Trim(ifd0?.GetDescription(ExifDirectoryBase.TagModel)),
                orientation);
        }
        catch
        {
            return null;
        }
    }

    private static (int Width, int Height) ReadDimensions(IReadOnlyList<Directory> dirs)
    {
        foreach (var d in dirs)
        {
            foreach (var tag in d.Tags)
            {
                if (tag.Name is "Image Width" or "Exif Image Width" &&
                    d.TryGetInt32(tag.Type, out var w) && w > 0)
                {
                    foreach (var d2 in dirs)
                    foreach (var t2 in d2.Tags)
                        if (t2.Name is "Image Height" or "Exif Image Height" &&
                            d2.TryGetInt32(t2.Type, out var h) && h > 0)
                            return (w, h);
                }
            }
        }
        return (0, 0);
    }

    private static string? Trim(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > 100 ? s[..100] : s;
    }
}
