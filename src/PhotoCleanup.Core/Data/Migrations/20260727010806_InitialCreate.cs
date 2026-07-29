using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PhotoCleanup.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DupGroups",
                columns: table => new
                {
                    GroupId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GroupType = table.Column<byte>(type: "tinyint", nullable: false),
                    MemberCount = table.Column<int>(type: "int", nullable: false),
                    WastedBytes = table.Column<long>(type: "bigint", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ApprovedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResolvedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    GroupKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DupGroups", x => x.GroupId);
                });

            migrationBuilder.CreateTable(
                name: "Roots",
                columns: table => new
                {
                    RootId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Path = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    AddedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastScanUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Roots", x => x.RootId);
                });

            migrationBuilder.CreateTable(
                name: "Files",
                columns: table => new
                {
                    FileId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    RootId = table.Column<int>(type: "int", nullable: false),
                    RelativePath = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    PathHash = table.Column<byte[]>(type: "varbinary(32)", maxLength: 32, nullable: false),
                    FileName = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    Extension = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    NameKey = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ModifiedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    IsPlaceholder = table.Column<bool>(type: "bit", nullable: false),
                    IsReadOnly = table.Column<bool>(type: "bit", nullable: false),
                    IsImage = table.Column<bool>(type: "bit", nullable: false),
                    IsVideo = table.Column<bool>(type: "bit", nullable: false),
                    QuickHash = table.Column<byte[]>(type: "varbinary(16)", maxLength: 16, nullable: true),
                    Sha256 = table.Column<byte[]>(type: "varbinary(32)", maxLength: 32, nullable: true),
                    PHash = table.Column<byte[]>(type: "varbinary(8)", maxLength: 8, nullable: true),
                    VideoFingerprint = table.Column<byte[]>(type: "varbinary(64)", maxLength: 64, nullable: true),
                    ScanState = table.Column<byte>(type: "tinyint", nullable: false),
                    ScanError = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true),
                    LastSeenUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    IsMissing = table.Column<bool>(type: "bit", nullable: false),
                    IsQuarantined = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Files", x => x.FileId);
                    table.ForeignKey(
                        name: "FK_Files_Roots_RootId",
                        column: x => x.RootId,
                        principalTable: "Roots",
                        principalColumn: "RootId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Actions",
                columns: table => new
                {
                    ActionId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    FileId = table.Column<long>(type: "bigint", nullable: false),
                    ActionType = table.Column<byte>(type: "tinyint", nullable: false),
                    OriginalPath = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    QuarantinePath = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    Sha256AtAction = table.Column<byte[]>(type: "varbinary(32)", maxLength: 32, nullable: true),
                    PerformedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RestoredUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    PurgedUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Note = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Actions", x => x.ActionId);
                    table.ForeignKey(
                        name: "FK_Actions_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "FileId");
                });

            migrationBuilder.CreateTable(
                name: "DupMembers",
                columns: table => new
                {
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    FileId = table.Column<long>(type: "bigint", nullable: false),
                    IsKeeper = table.Column<bool>(type: "bit", nullable: false),
                    Distance = table.Column<byte>(type: "tinyint", nullable: false),
                    KeeperReason = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DupMembers", x => new { x.GroupId, x.FileId });
                    table.ForeignKey(
                        name: "FK_DupMembers_DupGroups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "DupGroups",
                        principalColumn: "GroupId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DupMembers_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "FileId");
                });

            migrationBuilder.CreateTable(
                name: "ImageMeta",
                columns: table => new
                {
                    FileId = table.Column<long>(type: "bigint", nullable: false),
                    Width = table.Column<int>(type: "int", nullable: false),
                    Height = table.Column<int>(type: "int", nullable: false),
                    DateTakenUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CameraMake = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    CameraModel = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Orientation = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImageMeta", x => x.FileId);
                    table.ForeignKey(
                        name: "FK_ImageMeta_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "FileId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "VideoMeta",
                columns: table => new
                {
                    FileId = table.Column<long>(type: "bigint", nullable: false),
                    Width = table.Column<int>(type: "int", nullable: false),
                    Height = table.Column<int>(type: "int", nullable: false),
                    DurationSeconds = table.Column<double>(type: "float", nullable: false),
                    Bitrate = table.Column<long>(type: "bigint", nullable: false),
                    Codec = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: true),
                    FrameRate = table.Column<double>(type: "float", nullable: false),
                    RecordedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoMeta", x => x.FileId);
                    table.ForeignKey(
                        name: "FK_VideoMeta_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "FileId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Actions_FileId_ActionType",
                table: "Actions",
                columns: new[] { "FileId", "ActionType" });

            migrationBuilder.CreateIndex(
                name: "IX_Actions_PerformedUtc",
                table: "Actions",
                column: "PerformedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_DupGroups_GroupType_ResolvedUtc",
                table: "DupGroups",
                columns: new[] { "GroupType", "ResolvedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_DupGroups_WastedBytes",
                table: "DupGroups",
                column: "WastedBytes");

            migrationBuilder.CreateIndex(
                name: "IX_DupMembers_FileId",
                table: "DupMembers",
                column: "FileId");

            migrationBuilder.CreateIndex(
                name: "IX_Files_IsImage_IsQuarantined",
                table: "Files",
                columns: new[] { "IsImage", "IsQuarantined" },
                filter: "[PHash] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Files_IsVideo_IsQuarantined",
                table: "Files",
                columns: new[] { "IsVideo", "IsQuarantined" },
                filter: "[VideoFingerprint] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Files_NameKey",
                table: "Files",
                column: "NameKey");

            migrationBuilder.CreateIndex(
                name: "IX_Files_QuickHash",
                table: "Files",
                column: "QuickHash",
                filter: "[QuickHash] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Files_RootId_PathHash",
                table: "Files",
                columns: new[] { "RootId", "PathHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Files_ScanState_IsQuarantined",
                table: "Files",
                columns: new[] { "ScanState", "IsQuarantined" });

            migrationBuilder.CreateIndex(
                name: "IX_Files_Sha256",
                table: "Files",
                column: "Sha256",
                filter: "[Sha256] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Files_SizeBytes",
                table: "Files",
                column: "SizeBytes")
                .Annotation("SqlServer:Include", new[] { "FileId", "RootId", "ScanState" });

            migrationBuilder.CreateIndex(
                name: "IX_Roots_Path",
                table: "Roots",
                column: "Path",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Actions");

            migrationBuilder.DropTable(
                name: "DupMembers");

            migrationBuilder.DropTable(
                name: "ImageMeta");

            migrationBuilder.DropTable(
                name: "VideoMeta");

            migrationBuilder.DropTable(
                name: "DupGroups");

            migrationBuilder.DropTable(
                name: "Files");

            migrationBuilder.DropTable(
                name: "Roots");
        }
    }
}
