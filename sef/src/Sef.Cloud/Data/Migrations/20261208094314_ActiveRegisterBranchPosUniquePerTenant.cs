using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sef.Cloud.Data.Migrations
{
    /// <inheritdoc />
    public partial class ActiveRegisterBranchPosUniquePerTenant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_registers_TenantId_Branch_Pos",
                schema: "sef",
                table: "registers",
                columns: new[] { "TenantId", "Branch", "Pos" },
                unique: true,
                filter: "\"IsActive\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_registers_TenantId_Branch_Pos",
                schema: "sef",
                table: "registers");
        }
    }
}
