using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pako.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUniqueBillVendorReference : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_bills_CompanyId_PartnerId_VendorReference",
                table: "bills",
                columns: new[] { "CompanyId", "PartnerId", "VendorReference" },
                unique: true,
                filter: "\"VendorReference\" IS NOT NULL AND \"State\" != 'Cancelled'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_bills_CompanyId_PartnerId_VendorReference",
                table: "bills");
        }
    }
}
