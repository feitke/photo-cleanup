using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PhotoCleanup.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class PerceptualHash256 : Migration
    {
        // Two filtered indexes reference the hash columns in their WHERE clause:
        //
        //   IX_Files_IsImage_IsQuarantined   ... WHERE [PHash] IS NULL
        //   IX_Files_IsVideo_IsQuarantined   ... WHERE [VideoFingerprint] IS NULL
        //
        // SQL Server refuses to ALTER a column any index depends on, including a dependency that
        // exists only through a filter predicate (error 5074). EF's scaffolder does not detect
        // filter-only dependencies, so the generated migration has to drop these indexes and
        // recreate them around the column changes.

        private const string ImageIndex = "IX_Files_IsImage_IsQuarantined";
        private const string VideoIndex = "IX_Files_IsVideo_IsQuarantined";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Dropped first, before the bulk updates below: both indexes are filtered on the very
            // columns being nulled out, so leaving them in place would make SQL Server maintain
            // them through every one of those row updates for no benefit.
            migrationBuilder.DropIndex(name: ImageIndex, table: "Files");
            migrationBuilder.DropIndex(name: VideoIndex, table: "Files");

            // The perceptual hash changed from a 64-bit difference hash to a 256-bit DCT hash.
            // Old values are not merely narrower, they are a different function - and widening a
            // binary column pads rather than converts, so leaving them would silently compare
            // padded nonsense. Clear them and let the next scan recompute; the pipeline already
            // selects rows where the hash is NULL.
            migrationBuilder.Sql("UPDATE dbo.Files SET PHash = NULL WHERE PHash IS NOT NULL;");
            migrationBuilder.Sql("UPDATE dbo.Files SET VideoFingerprint = NULL WHERE VideoFingerprint IS NOT NULL;");

            // Groups built from the old hash are not trustworthy. Unresolved ones are rebuilt by
            // the next scan anyway; resolved ones are history and are left untouched.
            migrationBuilder.Sql(
                "DELETE FROM dbo.DupMembers WHERE GroupId IN " +
                "(SELECT GroupId FROM dbo.DupGroups WHERE ResolvedUtc IS NULL AND GroupType IN (1, 3));");
            migrationBuilder.Sql(
                "DELETE FROM dbo.DupGroups WHERE ResolvedUtc IS NULL AND GroupType IN (1, 3);");

            migrationBuilder.AlterColumn<byte[]>(
                name: "VideoFingerprint",
                table: "Files",
                type: "varbinary(400)",
                maxLength: 400,
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(64)",
                oldMaxLength: 64,
                oldNullable: true);

            migrationBuilder.AlterColumn<byte[]>(
                name: "PHash",
                table: "Files",
                type: "varbinary(32)",
                maxLength: 32,
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(8)",
                oldMaxLength: 8,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: ImageIndex,
                table: "Files",
                columns: new[] { "IsImage", "IsQuarantined" },
                filter: "[PHash] IS NULL");

            migrationBuilder.CreateIndex(
                name: VideoIndex,
                table: "Files",
                columns: new[] { "IsVideo", "IsQuarantined" },
                filter: "[VideoFingerprint] IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Narrowing back would truncate 256-bit hashes into a column that cannot hold them,
            // so clear the values here too rather than corrupting them.
            migrationBuilder.Sql("UPDATE dbo.Files SET PHash = NULL WHERE PHash IS NOT NULL;");
            migrationBuilder.Sql("UPDATE dbo.Files SET VideoFingerprint = NULL WHERE VideoFingerprint IS NOT NULL;");

            migrationBuilder.DropIndex(name: ImageIndex, table: "Files");
            migrationBuilder.DropIndex(name: VideoIndex, table: "Files");

            migrationBuilder.AlterColumn<byte[]>(
                name: "VideoFingerprint",
                table: "Files",
                type: "varbinary(64)",
                maxLength: 64,
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(400)",
                oldMaxLength: 400,
                oldNullable: true);

            migrationBuilder.AlterColumn<byte[]>(
                name: "PHash",
                table: "Files",
                type: "varbinary(8)",
                maxLength: 8,
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "varbinary(32)",
                oldMaxLength: 32,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: ImageIndex,
                table: "Files",
                columns: new[] { "IsImage", "IsQuarantined" },
                filter: "[PHash] IS NULL");

            migrationBuilder.CreateIndex(
                name: VideoIndex,
                table: "Files",
                columns: new[] { "IsVideo", "IsQuarantined" },
                filter: "[VideoFingerprint] IS NULL");
        }
    }
}
