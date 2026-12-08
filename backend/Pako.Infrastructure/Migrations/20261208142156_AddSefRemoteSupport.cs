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

            migrationBuilder.CreateIndex(
                name: "IX_pos_registers_SefRegisterId",
                table: "pos_registers",
                column: "SefRegisterId",
                unique: true,
                filter: "\"SefRegisterId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sef_credentials");

            migrationBuilder.DropIndex(
                name: "IX_pos_registers_SefRegisterId",
                table: "pos_registers");

            migrationBuilder.DropColumn(
                name: "SefRegisterId",
                table: "pos_registers");
        }
    }
}
