using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSpecFleetFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SpecDefault",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SpecDraftNUBatch",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SpecDraftSampling",
                table: "ModelPresets",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SpecDraftThreadsBatch",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SpecNgramModNMatch",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SpecNgramModNMax",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SpecNgramModNMin",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SpecDefault",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "SpecDraftNUBatch",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "SpecDraftSampling",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "SpecDraftThreadsBatch",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "SpecNgramModNMatch",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "SpecNgramModNMax",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "SpecNgramModNMin",
                table: "ModelPresets");
        }
    }
}
