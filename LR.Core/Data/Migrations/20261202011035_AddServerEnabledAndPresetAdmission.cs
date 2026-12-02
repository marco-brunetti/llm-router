using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LR.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddServerEnabledAndPresetAdmission : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DisabledAtUtc",
                table: "ServerInstances",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DisabledReason",
                table: "ServerInstances",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DrainDeadlineUtc",
                table: "ServerInstances",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsEnabled",
                table: "ServerInstances",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "PendingStop",
                table: "ServerInstances",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "AdmissionClass",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "IdleUnloadMinutes",
                table: "ModelPresets",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DisabledAtUtc",
                table: "ServerInstances");

            migrationBuilder.DropColumn(
                name: "DisabledReason",
                table: "ServerInstances");

            migrationBuilder.DropColumn(
                name: "DrainDeadlineUtc",
                table: "ServerInstances");

            migrationBuilder.DropColumn(
                name: "IsEnabled",
                table: "ServerInstances");

            migrationBuilder.DropColumn(
                name: "PendingStop",
                table: "ServerInstances");

            migrationBuilder.DropColumn(
                name: "AdmissionClass",
                table: "ModelPresets");

            migrationBuilder.DropColumn(
                name: "IdleUnloadMinutes",
                table: "ModelPresets");
        }
    }
}
