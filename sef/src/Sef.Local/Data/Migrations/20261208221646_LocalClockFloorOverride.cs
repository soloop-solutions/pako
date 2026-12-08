using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sef.Local.Data.Migrations
{
    /// <inheritdoc />
    public partial class LocalClockFloorOverride : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ClockFloor",
                table: "local_settings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClockFloorMarks",
                table: "local_settings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "local_settings",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ClockFloor", "ClockFloorMarks" },
                values: new object[] { null, null });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ClockFloor",
                table: "local_settings");

            migrationBuilder.DropColumn(
                name: "ClockFloorMarks",
                table: "local_settings");
        }
    }
}
