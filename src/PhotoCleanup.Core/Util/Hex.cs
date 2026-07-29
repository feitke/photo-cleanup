namespace PhotoCleanup.Core.Util;

public static class Hex
{
    public static string ToHex(this byte[]? bytes) => bytes is null ? "" : Convert.ToHexString(bytes);

    public static string Short(this byte[]? bytes, int chars = 12)
    {
        var s = bytes.ToHex();
        return s.Length <= chars ? s : s[..chars];
    }

    public static string HumanBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : $"{v:0.##} {units[u]}";
    }
}
