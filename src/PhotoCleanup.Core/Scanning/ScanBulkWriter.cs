using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using PhotoCleanup.Core.Grouping;
using PhotoCleanup.Core.Options;

namespace PhotoCleanup.Core.Scanning;

/// <summary>
/// Writes enumerated files with SqlBulkCopy into a session temp table, then reconciles into dbo.Files.
/// EF Core row-by-row inserts are the wrong tool here: a large library produces hundreds of thousands
/// of rows and change-tracking overhead dominates.
///
/// Reconciliation is idempotent. A file whose size and timestamp are unchanged keeps its hashes;
/// a file that changed has its hashes cleared and is re-queued for the pipeline.
/// </summary>
public sealed class ScanBulkWriter : IAsyncDisposable
{
    private readonly SqlConnection _conn;
    private readonly PhotoCleanupOptions _options;
    private readonly int _rootId;
    private readonly DateTime _scanStartUtc;
    private DataTable _table = CreateTable();

    private ScanBulkWriter(SqlConnection conn, PhotoCleanupOptions options, int rootId, DateTime scanStartUtc)
    {
        _conn = conn;
        _options = options;
        _rootId = rootId;
        _scanStartUtc = scanStartUtc;
    }

    public int RowsStaged { get; private set; }

    public static async Task<ScanBulkWriter> CreateAsync(
        string connectionString, PhotoCleanupOptions options, int rootId, CancellationToken ct)
    {
        var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        var writer = new ScanBulkWriter(conn, options, rootId, DateTime.UtcNow);
        await writer.CreateStagingTableAsync(ct);
        return writer;
    }

    private async Task CreateStagingTableAsync(CancellationToken ct)
    {
        const string sql = """
            CREATE TABLE #Staging (
                RootId        INT            NOT NULL,
                PathHash      BINARY(32)     NOT NULL,
                RelativePath  NVARCHAR(2000) NOT NULL,
                FileName      NVARCHAR(400)  NOT NULL,
                Extension     NVARCHAR(32)   NOT NULL,
                NameKey       NVARCHAR(400)  NOT NULL,
                SizeBytes     BIGINT         NOT NULL,
                CreatedUtc    DATETIME2      NOT NULL,
                ModifiedUtc   DATETIME2      NOT NULL,
                IsPlaceholder BIT            NOT NULL,
                IsReadOnly    BIT            NOT NULL,
                IsImage       BIT            NOT NULL,
                IsVideo       BIT            NOT NULL,
                LastSeenUtc   DATETIME2      NOT NULL
            );
            CREATE CLUSTERED INDEX IX_Staging ON #Staging (RootId, PathHash);
            """;
        await using var cmd = new SqlCommand(sql, _conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task AddAsync(ScannedFile f, CancellationToken ct)
    {
        var row = _table.NewRow();
        row["RootId"] = _rootId;
        row["PathHash"] = HashPath(f.RelativePath);
        row["RelativePath"] = Truncate(f.RelativePath, 2000);
        row["FileName"] = Truncate(f.FileName, 400);
        row["Extension"] = Truncate(f.Extension, 32);
        row["NameKey"] = Truncate(NameNormalizer.ToKey(f.FileName), 400);
        row["SizeBytes"] = f.SizeBytes;
        row["CreatedUtc"] = f.CreatedUtc;
        row["ModifiedUtc"] = f.ModifiedUtc;
        row["IsPlaceholder"] = f.IsPlaceholder;
        row["IsReadOnly"] = f.IsReadOnly;
        row["IsImage"] = _options.ImageExtensions.Contains(f.Extension);
        row["IsVideo"] = _options.VideoExtensions.Contains(f.Extension);
        row["LastSeenUtc"] = _scanStartUtc;
        _table.Rows.Add(row);

        if (_table.Rows.Count >= _options.BulkBatchSize)
            await FlushAsync(ct);
    }

    public async Task FlushAsync(CancellationToken ct)
    {
        if (_table.Rows.Count == 0) return;

        using var bulk = new SqlBulkCopy(_conn)
        {
            DestinationTableName = "#Staging",
            BatchSize = _options.BulkBatchSize,
            BulkCopyTimeout = 0
        };
        foreach (DataColumn c in _table.Columns)
            bulk.ColumnMappings.Add(c.ColumnName, c.ColumnName);

        await bulk.WriteToServerAsync(_table, ct);
        RowsStaged += _table.Rows.Count;
        _table.Clear();
    }

    public sealed record ReconcileResult(
        int Staged, int StagedDistinct, int Inserted, int Changed, int Missing, int RootTotal, int RootLive)
    {
        /// <summary>True when the catalogue does not account for everything the walk staged.
        /// Silently losing rows here is the difference between scanning a library and scanning
        /// a fraction of it, so it is checked rather than assumed.</summary>
        public bool HasDiscrepancy => RootLive != StagedDistinct;
    }

    /// <summary>
    /// Merges staged rows into dbo.Files and flags rows this scan did not see as missing, then
    /// verifies the result: the number of live rows for this root must equal the number of
    /// distinct paths staged. Anything else means rows were lost or wrongly flagged.
    /// </summary>
    public async Task<ReconcileResult> ReconcileAsync(CancellationToken ct)
    {
        await FlushAsync(ct);

        var staged = await ScalarAsync("SELECT COUNT(*) FROM #Staging", ct);
        var stagedDistinct = await ScalarAsync(
            "SELECT COUNT(*) FROM (SELECT DISTINCT RootId, PathHash FROM #Staging) d", ct);

        // 1. Content changed since last scan -> discard hashes and re-queue.
        const string resetSql = """
            UPDATE T SET
                T.SizeBytes = S.SizeBytes, T.CreatedUtc = S.CreatedUtc, T.ModifiedUtc = S.ModifiedUtc,
                T.IsPlaceholder = S.IsPlaceholder, T.IsReadOnly = S.IsReadOnly,
                T.RelativePath = S.RelativePath, T.FileName = S.FileName, T.NameKey = S.NameKey,
                T.QuickHash = NULL, T.Sha256 = NULL, T.PHash = NULL, T.VideoFingerprint = NULL,
                T.ScanState = 0, T.ScanError = NULL,
                T.LastSeenUtc = S.LastSeenUtc, T.IsMissing = 0
            FROM dbo.Files T
            INNER JOIN #Staging S ON T.RootId = S.RootId AND T.PathHash = S.PathHash
            WHERE T.SizeBytes <> S.SizeBytes OR T.ModifiedUtc <> S.ModifiedUtc;
            """;
        var changed = await ExecAsync(resetSql, ct);

        // 2. Unchanged rows: refresh liveness only. Hashes are preserved, which is what makes
        //    a rescan take minutes instead of hours.
        const string touchSql = """
            UPDATE T SET T.LastSeenUtc = S.LastSeenUtc, T.IsMissing = 0, T.IsPlaceholder = S.IsPlaceholder
            FROM dbo.Files T
            INNER JOIN #Staging S ON T.RootId = S.RootId AND T.PathHash = S.PathHash
            WHERE T.LastSeenUtc <> S.LastSeenUtc OR T.IsMissing = 1;
            """;
        await ExecAsync(touchSql, ct);

        // 3. New files.
        const string insertSql = """
            INSERT INTO dbo.Files
                (RootId, PathHash, RelativePath, FileName, Extension, NameKey, SizeBytes,
                 CreatedUtc, ModifiedUtc, IsPlaceholder, IsReadOnly, IsImage, IsVideo,
                 ScanState, LastSeenUtc, IsMissing, IsQuarantined)
            SELECT S.RootId, S.PathHash, S.RelativePath, S.FileName, S.Extension, S.NameKey, S.SizeBytes,
                   S.CreatedUtc, S.ModifiedUtc, S.IsPlaceholder, S.IsReadOnly, S.IsImage, S.IsVideo,
                   0, S.LastSeenUtc, 0, 0
            FROM #Staging S
            WHERE NOT EXISTS (
                SELECT 1 FROM dbo.Files T WHERE T.RootId = S.RootId AND T.PathHash = S.PathHash);
            """;
        var inserted = await ExecAsync(insertSql, ct);

        // 4. Anything in this root the walk did not see has been moved or deleted outside the tool.
        //    Flag, never delete: the row is audit history.
        //
        //    Membership is decided by IDENTITY - is this path in #Staging - and deliberately not by
        //    comparing timestamps. The timestamp version of this statement was catastrophically
        //    wrong: SqlBulkCopy writes LastSeenUtc into a DATETIME2 column at full precision, while
        //    SqlCommand.Parameters.AddWithValue infers the legacy SqlDbType.DateTime for a
        //    System.DateTime, which has roughly 3.33 ms granularity and rounds to the nearest 1/300
        //    of a second. The parameter therefore rounded UP above the value just written, so
        //    "LastSeenUtc < @scanStart" matched every row the previous statement had refreshed and
        //    the scan flagged its entire catalogue - 520,408 files - as no longer present.
        //
        //    A semi-join cannot drift like that: either the path was staged or it was not.
        const string missingSql = """
            UPDATE T SET IsMissing = 1
            FROM dbo.Files T
            WHERE T.RootId = @rootId
              AND T.IsMissing = 0
              AND T.IsQuarantined = 0
              AND NOT EXISTS (SELECT 1 FROM #Staging S
                              WHERE S.RootId = T.RootId AND S.PathHash = T.PathHash);
            """;
        await using var cmd = new SqlCommand(missingSql, _conn);
        cmd.Parameters.Add("@rootId", SqlDbType.Int).Value = _rootId;
        cmd.CommandTimeout = 0;
        var missing = await cmd.ExecuteNonQueryAsync(ct);

        var rootTotal = await ScalarAsync($"SELECT COUNT(*) FROM dbo.Files WHERE RootId = {_rootId}", ct);
        var rootLive = await ScalarAsync(
            $"SELECT COUNT(*) FROM dbo.Files WHERE RootId = {_rootId} AND IsMissing = 0", ct);

        return new ReconcileResult(staged, stagedDistinct, inserted, changed, missing, rootTotal, rootLive);
    }

    private async Task<int> ScalarAsync(string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, _conn) { CommandTimeout = 0 };
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
    }

    private async Task<int> ExecAsync(string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, _conn) { CommandTimeout = 0 };
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public static byte[] HashPath(string relativePath) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(relativePath.ToLowerInvariant()));

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static DataTable CreateTable()
    {
        var t = new DataTable();
        t.Columns.Add("RootId", typeof(int));
        t.Columns.Add("PathHash", typeof(byte[]));
        t.Columns.Add("RelativePath", typeof(string));
        t.Columns.Add("FileName", typeof(string));
        t.Columns.Add("Extension", typeof(string));
        t.Columns.Add("NameKey", typeof(string));
        t.Columns.Add("SizeBytes", typeof(long));
        t.Columns.Add("CreatedUtc", typeof(DateTime));
        t.Columns.Add("ModifiedUtc", typeof(DateTime));
        t.Columns.Add("IsPlaceholder", typeof(bool));
        t.Columns.Add("IsReadOnly", typeof(bool));
        t.Columns.Add("IsImage", typeof(bool));
        t.Columns.Add("IsVideo", typeof(bool));
        t.Columns.Add("LastSeenUtc", typeof(DateTime));
        return t;
    }

    public async ValueTask DisposeAsync()
    {
        _table.Dispose();
        await _conn.DisposeAsync();
    }
}
