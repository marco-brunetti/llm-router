using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPlaygroundMediaMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Attachments",
                table: "PlaygroundRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "MediaDurationMs",
                table: "PlaygroundRuns",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MediaId",
                table: "PlaygroundRuns",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MediaMime",
                table: "PlaygroundRuns",
                type: "TEXT",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Modality",
                table: "PlaygroundRuns",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Task",
                table: "PlaygroundRuns",
                type: "TEXT",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Attachments",
                table: "PlaygroundRuns");

            migrationBuilder.DropColumn(
                name: "MediaDurationMs",
                table: "PlaygroundRuns");

            migrationBuilder.DropColumn(
                name: "MediaId",
                table: "PlaygroundRuns");

            migrationBuilder.DropColumn(
                name: "MediaMime",
                table: "PlaygroundRuns");

            migrationBuilder.DropColumn(
                name: "Modality",
                table: "PlaygroundRuns");

            migrationBuilder.DropColumn(
                name: "Task",
                table: "PlaygroundRuns");
        }
    }
}
