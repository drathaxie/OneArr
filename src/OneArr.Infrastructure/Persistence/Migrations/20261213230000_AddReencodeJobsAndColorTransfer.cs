using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneArr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReencodeJobsAndColorTransfer : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Re-encoder: persistent encode queue (rule snapshotted per job, restart-safe)
            // plus the probe's color transfer on MediaFiles so HDR sources can be skipped
            // from probe data. The new column is nullable: rows probed before this have
            // unknown transfer and are re-checked with a fresh probe before encoding.
            migrationBuilder.AddColumn<string>(
                name: "ColorTransfer",
                table: "MediaFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ReencodeJobs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    MediaFileId = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    SourcePath = table.Column<string>(type: "TEXT", nullable: false),
                    SourceSizeBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    TargetCodec = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Quality = table.Column<int>(type: "INTEGER", nullable: false),
                    Encoder = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    MaxHeight = table.Column<int>(type: "INTEGER", nullable: false),
                    MinSavingsPercent = table.Column<int>(type: "INTEGER", nullable: false),
                    SkipHdr = table.Column<bool>(type: "INTEGER", nullable: false),
                    ProgressPercent = table.Column<double>(type: "REAL", nullable: false),
                    EtaSeconds = table.Column<long>(type: "INTEGER", nullable: true),
                    TempPath = table.Column<string>(type: "TEXT", nullable: true),
                    OutputPath = table.Column<string>(type: "TEXT", nullable: true),
                    OutputSizeBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    QuarantinePath = table.Column<string>(type: "TEXT", nullable: true),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: true),
                    LogTail = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    StartedUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    FinishedUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReencodeJobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReencodeJobs_MediaFileId",
                table: "ReencodeJobs",
                column: "MediaFileId");

            migrationBuilder.CreateIndex(
                name: "IX_ReencodeJobs_Status_CreatedUtc",
                table: "ReencodeJobs",
                columns: new[] { "Status", "CreatedUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReencodeJobs");

            migrationBuilder.DropColumn(
                name: "ColorTransfer",
                table: "MediaFiles");
        }
    }
}
