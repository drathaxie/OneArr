using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneArr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddQuarantineAndSampledHash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Duplicate finder: quarantined files (moved to the recycle bin folder, undoable,
            // purged only past retention) plus a sampled-hash cache on MediaFiles for
            // exact-duplicate detection. All new MediaFiles columns are nullable: existing
            // rows simply have no cached hash until a preview computes one.
            migrationBuilder.AddColumn<string>(
                name: "SampledHash",
                table: "MediaFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SampledHashMtimeTicks",
                table: "MediaFiles",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SampledHashSizeBytes",
                table: "MediaFiles",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "QuarantinedFiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    MediaFileId = table.Column<int>(type: "INTEGER", nullable: false),
                    OriginalPath = table.Column<string>(type: "TEXT", nullable: false),
                    QuarantinePath = table.Column<string>(type: "TEXT", nullable: false),
                    SizeBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    SidecarsJson = table.Column<string>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    QuarantinedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ResolvedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_QuarantinedFiles", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_QuarantinedFiles_MediaFileId",
                table: "QuarantinedFiles",
                column: "MediaFileId");

            migrationBuilder.CreateIndex(
                name: "IX_QuarantinedFiles_State_QuarantinedAtUtc",
                table: "QuarantinedFiles",
                columns: new[] { "State", "QuarantinedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "QuarantinedFiles");

            migrationBuilder.DropColumn(
                name: "SampledHash",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "SampledHashMtimeTicks",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "SampledHashSizeBytes",
                table: "MediaFiles");
        }
    }
}
