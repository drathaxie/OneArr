using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OneArr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMediaFileProbe : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ffprobe results per library file. All nullable: existing rows are simply
            // unprobed (ProbedAtUtc null) until the scan/import trigger or the backfill
            // reaches them. ProbeError distinguishes "probe failed" from "never probed".
            migrationBuilder.AddColumn<string>(
                name: "AudioTracksJson",
                table: "MediaFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "BitrateBps",
                table: "MediaFiles",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Container",
                table: "MediaFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "DurationSeconds",
                table: "MediaFiles",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProbeError",
                table: "MediaFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ProbedAtUtc",
                table: "MediaFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SubtitleTracksJson",
                table: "MediaFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VideoCodec",
                table: "MediaFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VideoHeight",
                table: "MediaFiles",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VideoWidth",
                table: "MediaFiles",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AudioTracksJson",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "BitrateBps",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "Container",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "DurationSeconds",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "ProbeError",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "ProbedAtUtc",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "SubtitleTracksJson",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "VideoCodec",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "VideoHeight",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "VideoWidth",
                table: "MediaFiles");
        }
    }
}
