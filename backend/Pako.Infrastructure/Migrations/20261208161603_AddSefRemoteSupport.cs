using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pako.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSefRemoteSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "SefCouponIdFloor",
                table: "pos_registers",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SefRegisterId",
                table: "pos_registers",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "sef_credentials",
                columns: table => new
                {
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProtectedToken = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SetAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SetByUserId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sef_credentials", x => x.CompanyId);
                    table.ForeignKey(
                        name: "FK_sef_credentials_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sef_shadow_results",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Fields = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sef_shadow_results", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_pos_registers_SefRegisterId",
                table: "pos_registers",
                column: "SefRegisterId",
                unique: true,
                filter: "\"SefRegisterId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_sef_shadow_results_CompanyId_At",
                table: "sef_shadow_results",
                columns: new[] { "CompanyId", "At" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sef_credentials");

            migrationBuilder.DropTable(
                name: "sef_shadow_results");

            migrationBuilder.DropIndex(
                name: "IX_pos_registers_SefRegisterId",
                table: "pos_registers");

            migrationBuilder.DropColumn(
                name: "SefCouponIdFloor",
                table: "pos_registers");

            migrationBuilder.DropColumn(
                name: "SefRegisterId",
                table: "pos_registers");
        }
    }
}
