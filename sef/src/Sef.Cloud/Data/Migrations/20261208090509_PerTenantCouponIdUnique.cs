using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sef.Cloud.Data.Migrations
{
    /// <inheritdoc />
    public partial class PerTenantCouponIdUnique : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_coupons_TenantId_RegisterId_CouponId",
                schema: "sef",
                table: "coupons");

            migrationBuilder.CreateIndex(
                name: "IX_coupons_TenantId_CouponId",
                schema: "sef",
                table: "coupons",
                columns: new[] { "TenantId", "CouponId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_coupons_TenantId_CouponId",
                schema: "sef",
                table: "coupons");

            migrationBuilder.CreateIndex(
                name: "IX_coupons_TenantId_RegisterId_CouponId",
                schema: "sef",
                table: "coupons",
                columns: new[] { "TenantId", "RegisterId", "CouponId" },
                unique: true);
        }
    }
}
