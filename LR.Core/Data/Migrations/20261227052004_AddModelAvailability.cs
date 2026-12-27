using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddModelAvailability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsModelAvailable",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ModelAvailabilityCheckedAt",
                table: "ModelPresets",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ModelUnavailableReason",
                table: "ModelPresets",
                type: "TEXT",
                maxLength: 1024,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsModelAvailable",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "ModelAvailabilityCheckedAt",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "ModelUnavailableReason",
                table: "ModelPresets");
        }
    }
}
