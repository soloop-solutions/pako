using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Sef.Local.Data;

#nullable disable

namespace Sef.Local.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialLocalSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "api_credentials",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TenantId = table.Column<Guid>(type: "TEXT", nullable: false),
                    KeyHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    RegisterId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastUsedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_api_credentials", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "audit_events",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TenantId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CredentialId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    RegisterId = table.Column<Guid>(type: "TEXT", nullable: true),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Detail = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    Sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    PrevHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Hash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit_events", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "local_settings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    TenantId = table.Column<Guid>(type: "TEXT", nullable: true),
                    BoundAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RestoredAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_local_settings", x => x.Id);
                    table.CheckConstraint("CK_local_settings_single_row", "\"Id\" = 1");
                });

            migrationBuilder.CreateTable(
                name: "registers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TenantId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Branch = table.Column<int>(type: "INTEGER", nullable: false),
                    Pos = table.Column<int>(type: "INTEGER", nullable: false),
                    BusinessId = table.Column<string>(type: "TEXT", nullable: false),
                    NuiOrFiscalNo = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    StoreLocation = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    EncryptedPrivateKeyPem = table.Column<string>(type: "TEXT", nullable: true),
                    CertificatePem = table.Column<string>(type: "TEXT", nullable: true),
                    ApplicationId = table.Column<string>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CouponIdFloor = table.Column<long>(type: "INTEGER", nullable: false),
                    DailyNumberFloor = table.Column<int>(type: "INTEGER", nullable: false),
                    DailyNumberFloorDate = table.Column<DateOnly>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_registers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "transmission_log",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TenantId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RegisterId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CouponId = table.Column<long>(type: "INTEGER", nullable: false),
                    CouponTotal = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                    Result = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    HttpStatus = table.Column<int>(type: "INTEGER", nullable: true),
                    AtkMessage = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    DurationMs = table.Column<int>(type: "INTEGER", nullable: false),
                    AttemptNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Timestamp = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_transmission_log", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "coupons",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TenantId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RegisterId = table.Column<Guid>(type: "TEXT", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    RequestHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    CouponId = table.Column<long>(type: "INTEGER", nullable: false),
                    DailyNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    ReferenceCouponId = table.Column<long>(type: "INTEGER", nullable: true),
                    VerificationNo = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    IssuedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PosCouponDetails = table.Column<string>(type: "TEXT", nullable: false),
                    Signature = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    QrCode = table.Column<string>(type: "TEXT", nullable: false),
                    CertificateThumbprint = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    State = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    AtkTransactionNo = table.Column<string>(type: "TEXT", nullable: true),
                    AtkError = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    SentAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    SendBy = table.Column<DateTime>(type: "TEXT", nullable: true),
                    NextRetryAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_coupons", x => x.Id);
                    table.ForeignKey(
                        name: "FK_coupons_registers_RegisterId",
                        column: x => x.RegisterId,
                        principalTable: "registers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "register_certificates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TenantId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RegisterId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CertificatePem = table.Column<string>(type: "TEXT", nullable: false),
                    Thumbprint = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    NotBefore = table.Column<DateTime>(type: "TEXT", nullable: true),
                    NotAfter = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ReplacedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_register_certificates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_register_certificates_registers_RegisterId",
                        column: x => x.RegisterId,
                        principalTable: "registers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "local_settings",
                columns: new[] { "Id", "BoundAt", "RestoredAt", "TenantId" },
                values: new object[] { 1, null, null, null });

            migrationBuilder.CreateIndex(
                name: "IX_api_credentials_KeyHash",
                table: "api_credentials",
                column: "KeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_api_credentials_TenantId",
                table: "api_credentials",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_TenantId_At",
                table: "audit_events",
                columns: new[] { "TenantId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_TenantId_Sequence",
                table: "audit_events",
                columns: new[] { "TenantId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_coupons_RegisterId",
                table: "coupons",
                column: "RegisterId");

            migrationBuilder.CreateIndex(
                name: "IX_coupons_State_NextRetryAt",
                table: "coupons",
                columns: new[] { "State", "NextRetryAt" });

            migrationBuilder.CreateIndex(
                name: "IX_coupons_TenantId_CouponId",
                table: "coupons",
                columns: new[] { "TenantId", "CouponId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_coupons_TenantId_IdempotencyKey",
                table: "coupons",
                columns: new[] { "TenantId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_coupons_TenantId_IssuedAt_CouponId",
                table: "coupons",
                columns: new[] { "TenantId", "IssuedAt", "CouponId" });

            migrationBuilder.CreateIndex(
                name: "IX_register_certificates_RegisterId",
                table: "register_certificates",
                column: "RegisterId");

            migrationBuilder.CreateIndex(
                name: "IX_register_certificates_TenantId_RegisterId_ReplacedAt",
                table: "register_certificates",
                columns: new[] { "TenantId", "RegisterId", "ReplacedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_registers_TenantId_Branch_Pos",
                table: "registers",
                columns: new[] { "TenantId", "Branch", "Pos" },
                unique: true,
                filter: "\"IsActive\"");

            migrationBuilder.CreateIndex(
                name: "IX_transmission_log_TenantId_RegisterId_Timestamp",
                table: "transmission_log",
                columns: new[] { "TenantId", "RegisterId", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_transmission_log_TenantId_Timestamp",
                table: "transmission_log",
                columns: new[] { "TenantId", "Timestamp" });

            foreach (var sql in LocalSchemaSql.CreateTriggers) migrationBuilder.Sql(sql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var sql in LocalSchemaSql.DropTriggers) migrationBuilder.Sql(sql);

            migrationBuilder.DropTable(
                name: "api_credentials");

            migrationBuilder.DropTable(
                name: "audit_events");

            migrationBuilder.DropTable(
                name: "coupons");

            migrationBuilder.DropTable(
                name: "local_settings");

            migrationBuilder.DropTable(
                name: "register_certificates");

            migrationBuilder.DropTable(
                name: "transmission_log");

            migrationBuilder.DropTable(
                name: "registers");
        }
    }
}
