using System.Data;
using Microsoft.Data.SqlClient;

namespace PhotoCleanup.Core.Pipeline;

public sealed record HashUpdate(long FileId, byte[]? QuickHash, byte[]? Sha256, byte[]? PHash, byte ScanState, string? Error)
{
    /// <summary>Concatenated per-frame hashes for video. Null for every other stage.</summary>
    public byte[]? VideoFingerprint { get; init; }
}

/// <summary>
/// Applies computed hashes back to dbo.Files in bulk. Individual EF updates would issue one
/// round trip per file; a staged bulk copy plus a single joined UPDATE keeps the write cost
/// proportional to batches rather than to files.
/// </summary>
public static class HashBulkUpdater
{
    public static async Task ApplyAsync(string connectionString, IReadOnlyList<HashUpdate> updates, CancellationToken ct)
    {
        if (updates.Count == 0) return;

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string createSql = """
            CREATE TABLE #HashUpdate (
                FileId    BIGINT       NOT NULL PRIMARY KEY,
                QuickHash BINARY(16)   NULL,
                Sha256    BINARY(32)   NULL,
                PHash     BINARY(32)   NULL,
                VideoFingerprint VARBINARY(400) NULL,
                ScanState TINYINT      NOT NULL,
                ScanError NVARCHAR(400) NULL
            );
            """;
        await using (var cmd = new SqlCommand(createSql, conn))
            await cmd.ExecuteNonQueryAsync(ct);

        using var table = new DataTable();
        table.Columns.Add("FileId", typeof(long));
        table.Columns.Add("QuickHash", typeof(byte[]));
        table.Columns.Add("Sha256", typeof(byte[]));
        table.Columns.Add("PHash", typeof(byte[]));
        table.Columns.Add("VideoFingerprint", typeof(byte[]));
        table.Columns.Add("ScanState", typeof(byte));
        table.Columns.Add("ScanError", typeof(string));

        foreach (var u in updates)
        {
            var r = table.NewRow();
            r["FileId"] = u.FileId;
            r["QuickHash"] = (object?)u.QuickHash ?? DBNull.Value;
            r["Sha256"] = (object?)u.Sha256 ?? DBNull.Value;
            r["PHash"] = (object?)u.PHash ?? DBNull.Value;
            r["VideoFingerprint"] = (object?)u.VideoFingerprint ?? DBNull.Value;
            r["ScanState"] = u.ScanState;
            r["ScanError"] = (object?)u.Error ?? DBNull.Value;
            table.Rows.Add(r);
        }

        using (var bulk = new SqlBulkCopy(conn) { DestinationTableName = "#HashUpdate", BulkCopyTimeout = 0 })
        {
            foreach (DataColumn c in table.Columns) bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);
            await bulk.WriteToServerAsync(table, ct);
        }

        // COALESCE so a stage only overwrites the columns it actually computed.
        const string applySql = """
            UPDATE T SET
                T.QuickHash = COALESCE(S.QuickHash, T.QuickHash),
                T.Sha256    = COALESCE(S.Sha256,    T.Sha256),
                T.PHash     = COALESCE(S.PHash,     T.PHash),
                T.VideoFingerprint = COALESCE(S.VideoFingerprint, T.VideoFingerprint),
                T.ScanState = S.ScanState,
                T.ScanError = S.ScanError
            FROM dbo.Files T INNER JOIN #HashUpdate S ON T.FileId = S.FileId;
            """;
        await using (var cmd = new SqlCommand(applySql, conn) { CommandTimeout = 0 })
            await cmd.ExecuteNonQueryAsync(ct);
    }
}
