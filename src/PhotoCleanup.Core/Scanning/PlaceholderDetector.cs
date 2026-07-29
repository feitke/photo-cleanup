namespace PhotoCleanup.Core.Scanning;

/// <summary>
/// Identifies cloud "Files On-Demand" placeholders (OneDrive, Drive, Dropbox) from the directory
/// entry alone. This MUST run before anything opens the file: a plain FileStream on a placeholder
/// silently triggers a full download, so scanning a 2 TB cloud-backed library without this check
/// would pull 2 TB over the network.
/// </summary>
public static class PlaceholderDetector
{
    // Not exposed by System.IO.FileAttributes; values from Win32 winnt.h.
    public const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;       // FILE_ATTRIBUTE_RECALL_ON_OPEN
    public const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000; // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    public static bool IsPlaceholder(FileAttributes attrs) =>
        attrs.HasFlag(RecallOnDataAccess) ||
        attrs.HasFlag(RecallOnOpen) ||
        attrs.HasFlag(FileAttributes.Offline);
}
