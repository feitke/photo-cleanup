using System.Text.RegularExpressions;

namespace PhotoCleanup.Core.Grouping;

/// <summary>
/// Strips the copy-suffixes that Windows, OneDrive and macOS append when a file is duplicated,
/// so "IMG_1234 (1).jpg" and "IMG_1234 - Copy.jpg" both reduce to "img_1234".
///
/// Deliberately conservative: it never strips a bare trailing "_1" or "-1", because that would
/// mangle real camera filenames such as IMG_1234 or DSC-0042.
/// </summary>
public static partial class NameNormalizer
{
    [GeneratedRegex(@"\s*\((\d{1,3})\)$", RegexOptions.CultureInvariant)]
    private static partial Regex ParenCounter();

    [GeneratedRegex(@"\s*-\s*copy$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DashCopy();

    [GeneratedRegex(@"\s+copy$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpaceCopy();

    [GeneratedRegex(@"[_-]copy$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnderscoreCopy();

    public static string ToKey(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrEmpty(name)) return "";

        // Peel suffixes repeatedly: "photo - Copy (2)" needs two passes.
        for (int i = 0; i < 4; i++)
        {
            var before = name;
            name = ParenCounter().Replace(name, "");
            name = DashCopy().Replace(name, "");
            name = UnderscoreCopy().Replace(name, "");
            name = SpaceCopy().Replace(name, "");
            if (name == before) break;
        }

        return name.Trim().ToLowerInvariant();
    }
}
