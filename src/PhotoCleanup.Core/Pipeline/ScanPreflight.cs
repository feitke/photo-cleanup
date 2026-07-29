using Microsoft.Data.SqlClient;
using PhotoCleanup.Core.Options;

namespace PhotoCleanup.Core.Pipeline;

public sealed record PreflightIssue(string Title, string Detail, bool IsFatal);

/// <summary>
/// Checks the things that otherwise fail slowly and invisibly, and checks them BEFORE the scan
/// starts so the user gets an immediate, specific message rather than a progress bar that sits
/// at 0% for half a minute and then gives up.
///
/// The SQL check matters more than it looks: the pipeline opens its own SqlConnection for bulk
/// copy, separately from EF. If that one cannot connect, the app still starts and the UI still
/// renders - the scan just hangs until the driver's connect timeout expires.
/// </summary>
public static class ScanPreflight
{
    public static async Task<List<PreflightIssue>> RunAsync(
        PhotoCleanupOptions options, string connectionString, CancellationToken ct = default)
    {
        var issues = new List<PreflightIssue>();

        // ---- Roots ----------------------------------------------------------------------
        if (options.Roots.Count == 0)
        {
            issues.Add(new PreflightIssue(
                "No folders configured",
                "Set \"Roots\" in appsettings.json to the folder(s) you want scanned, then restart.",
                IsFatal: true));
        }
        else
        {
            var usable = 0;
            foreach (var root in options.Roots)
            {
                string full;
                try { full = Path.GetFullPath(root); }
                catch (Exception ex)
                {
                    issues.Add(new PreflightIssue($"Invalid folder path: {root}", ex.Message, true));
                    continue;
                }

                if (!Directory.Exists(full))
                {
                    issues.Add(new PreflightIssue(
                        $"Folder not found: {full}",
                        "Check the path in appsettings.json. Backslashes must be doubled in JSON.",
                        IsFatal: true));
                    continue;
                }

                try
                {
                    // Touch the directory to surface permission problems now rather than mid-scan.
                    _ = Directory.EnumerateFileSystemEntries(full).Take(1).ToList();
                    usable++;
                }
                catch (Exception ex)
                {
                    issues.Add(new PreflightIssue($"Cannot read folder: {full}", ex.Message, true));
                }
            }

            if (usable > 0) issues.RemoveAll(i => i.IsFatal && i.Title.StartsWith("No folders"));
        }

        // ---- SQL Server, with a short timeout so failure is fast ------------------------
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 5 };
            await using var conn = new SqlConnection(builder.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT 1", conn);
            await cmd.ExecuteScalarAsync(ct);
        }
        catch (Exception ex)
        {
            issues.Add(new PreflightIssue(
                "Cannot open a direct SQL Server connection",
                $"{ex.Message}\n\nThe scanner uses SqlBulkCopy on its own connection, separate from " +
                "Entity Framework, so the app can start successfully and still be unable to scan.",
                IsFatal: true));
        }

        return issues;
    }
}
