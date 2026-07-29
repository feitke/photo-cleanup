using System.Runtime.InteropServices;

namespace PhotoCleanup.Core.Util;

/// <summary>
/// Windows still applies MAX_PATH (260) to some code paths. Prefixing an absolute path with
/// \\?\ opts into the extended-length form. Harmless on other platforms (returns input unchanged).
/// </summary>
public static class LongPath
{
    private const int Threshold = 240;

    public static string Prefix(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return path;
        if (path.Length < Threshold) return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC" + path[1..];
        return @"\\?\" + path;
    }
}
