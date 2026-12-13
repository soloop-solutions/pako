using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sef.Cloud.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialSefSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "sef");

            migrationBuilder.CreateTable(
                name: "api_credentials",
                schema: "sef",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    KeyHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RegisterId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastUsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_api_credentials", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "audit_events",
                schema: "sef",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CredentialId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RegisterId = table.Column<Guid>(type: "uuid", nullable: true),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Detail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    PrevHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit_events", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "registers",
                schema: "sef",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Branch = table.Column<int>(type: "integer", nullable: false),
                    Pos = table.Column<int>(type: "integer", nullable: false),
                    BusinessId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    NuiOrFiscalNo = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StoreLocation = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    EncryptedPrivateKeyPem = table.Column<string>(type: "text", nullable: true),
                    CertificatePem = table.Column<string>(type: "text", nullable: true),
                    ApplicationId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CouponIdFloor = table.Column<long>(type: "bigint", nullable: false),
                    DailyNumberFloor = table.Column<int>(type: "integer", nullable: false),
                    DailyNumberFloorDate = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_registers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "transmission_log",
                schema: "sef",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegisterId = table.Column<Guid>(type: "uuid", nullable: false),
                    CouponId = table.Column<long>(type: "bigint", nullable: false),
                    CouponTotal = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Result = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    HttpStatus = table.Column<int>(type: "integer", nullable: true),
                    AtkMessage = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DurationMs = table.Column<int>(type: "integer", nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    Timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_transmission_log", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "coupons",
                schema: "sef",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegisterId = table.Column<Guid>(type: "uuid", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RequestHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CouponId = table.Column<long>(type: "bigint", nullable: false),
                    DailyNumber = table.Column<int>(type: "integer", nullable: false),
                    ReferenceCouponId = table.Column<long>(type: "bigint", nullable: true),
                    VerificationNo = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    IssuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PosCouponDetails = table.Column<string>(type: "text", nullable: false),
                    Signature = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    QrCode = table.Column<string>(type: "text", nullable: false),
                    CertificateThumbprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AtkTransactionNo = table.Column<decimal>(type: "numeric(20,0)", nullable: true),
                    AtkError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    SendBy = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextRetryAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_coupons", x => x.Id);
                    table.ForeignKey(
                        name: "FK_coupons_registers_RegisterId",
                        column: x => x.RegisterId,
                        principalSchema: "sef",
                        principalTable: "registers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "register_certificates",
                schema: "sef",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegisterId = table.Column<Guid>(type: "uuid", nullable: false),
                    CertificatePem = table.Column<string>(type: "text", nullable: false),
                    Thumbprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    NotBefore = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NotAfter = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReplacedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_register_certificates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_register_certificates_registers_RegisterId",
                        column: x => x.RegisterId,
                        principalSchema: "sef",
                        principalTable: "registers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_api_credentials_KeyHash",
                schema: "sef",
                table: "api_credentials",
                column: "KeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_api_credentials_TenantId",
                schema: "sef",
                table: "api_credentials",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_TenantId_At",
                schema: "sef",
                table: "audit_events",
                columns: new[] { "TenantId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_TenantId_Sequence",
                schema: "sef",
                table: "audit_events",
                columns: new[] { "TenantId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_coupons_RegisterId",
                schema: "sef",
                table: "coupons",
                column: "RegisterId");

            migrationBuilder.CreateIndex(
                name: "IX_coupons_State_NextRetryAt",
                schema: "sef",
                table: "coupons",
                columns: new[] { "State", "NextRetryAt" });

            migrationBuilder.CreateIndex(
                name: "IX_coupons_TenantId_CouponId",
                schema: "sef",
                table: "coupons",
                columns: new[] { "TenantId", "CouponId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_coupons_TenantId_IdempotencyKey",
                schema: "sef",
                table: "coupons",
                columns: new[] { "TenantId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_coupons_TenantId_IssuedAt_CouponId",
                schema: "sef",
                table: "coupons",
                columns: new[] { "TenantId", "IssuedAt", "CouponId" });

            migrationBuilder.CreateIndex(
                name: "IX_register_certificates_RegisterId",
                schema: "sef",
                table: "register_certificates",
                column: "RegisterId");

            migrationBuilder.CreateIndex(
                name: "IX_register_certificates_TenantId_RegisterId_ReplacedAt",
                schema: "sef",
                table: "register_certificates",
                columns: new[] { "TenantId", "RegisterId", "ReplacedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_registers_TenantId_Branch_Pos",
                schema: "sef",
                table: "registers",
                columns: new[] { "TenantId", "Branch", "Pos" },
                unique: true,
                filter: "\"IsActive\"");

            migrationBuilder.CreateIndex(
                name: "IX_transmission_log_TenantId_RegisterId_Timestamp",
                schema: "sef",
                table: "transmission_log",
                columns: new[] { "TenantId", "RegisterId", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_transmission_log_TenantId_Timestamp",
                schema: "sef",
                table: "transmission_log",
                columns: new[] { "TenantId", "Timestamp" });

            migrationBuilder.Sql(@"
                CREATE FUNCTION sef.coupons_write_once() RETURNS trigger AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'sef.coupons is write-once: DELETE is not allowed'
                            USING ERRCODE = 'integrity_constraint_violation';
                    END IF;
                    IF OLD.""Id"" IS DISTINCT FROM NEW.""Id"" OR
                       OLD.""TenantId"" IS DISTINCT FROM NEW.""TenantId"" OR
                       OLD.""RegisterId"" IS DISTINCT FROM NEW.""RegisterId"" OR
                       OLD.""IdempotencyKey"" IS DISTINCT FROM NEW.""IdempotencyKey"" OR
                       OLD.""RequestHash"" IS DISTINCT FROM NEW.""RequestHash"" OR
                       OLD.""Kind"" IS DISTINCT FROM NEW.""Kind"" OR
                       OLD.""CouponId"" IS DISTINCT FROM NEW.""CouponId"" OR
                       OLD.""DailyNumber"" IS DISTINCT FROM NEW.""DailyNumber"" OR
                       OLD.""ReferenceCouponId"" IS DISTINCT FROM NEW.""ReferenceCouponId"" OR
                       OLD.""VerificationNo"" IS DISTINCT FROM NEW.""VerificationNo"" OR
                       OLD.""IssuedAt"" IS DISTINCT FROM NEW.""IssuedAt"" OR
                       OLD.""PosCouponDetails"" IS DISTINCT FROM NEW.""PosCouponDetails"" OR
                       OLD.""Signature"" IS DISTINCT FROM NEW.""Signature"" OR
                       OLD.""QrCode"" IS DISTINCT FROM NEW.""QrCode"" OR
                       OLD.""CertificateThumbprint"" IS DISTINCT FROM NEW.""CertificateThumbprint"" OR
                       OLD.""SendBy"" IS DISTINCT FROM NEW.""SendBy"" OR
                       OLD.""CreatedAt"" IS DISTINCT FROM NEW.""CreatedAt"" THEN
                        RAISE EXCEPTION 'sef.coupons is write-once: the signed fields cannot be changed'
                            USING ERRCODE = 'integrity_constraint_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_sef_coupons_write_once
                BEFORE UPDATE OR DELETE ON sef.coupons
                FOR EACH ROW EXECUTE FUNCTION sef.coupons_write_once();");

            migrationBuilder.Sql(@"
                CREATE FUNCTION sef.coupons_no_truncate() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'sef.coupons is protected: TRUNCATE is not allowed'
                        USING ERRCODE = 'integrity_constraint_violation';
                END;
                $$ LANGUAGE plpgsql;");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_sef_coupons_no_truncate
                BEFORE TRUNCATE ON sef.coupons
                FOR EACH STATEMENT EXECUTE FUNCTION sef.coupons_no_truncate();");

            migrationBuilder.Sql(@"
                CREATE FUNCTION sef.register_certificates_write_once() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'sef.register_certificates is write-once: % is not allowed', TG_OP
                        USING ERRCODE = 'integrity_constraint_violation';
                END;
                $$ LANGUAGE plpgsql;");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_sef_register_certificates_write_once
                BEFORE UPDATE OR DELETE ON sef.register_certificates
                FOR EACH ROW EXECUTE FUNCTION sef.register_certificates_write_once();");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_sef_register_certificates_no_truncate
                BEFORE TRUNCATE ON sef.register_certificates
                FOR EACH STATEMENT EXECUTE FUNCTION sef.register_certificates_write_once();");

            migrationBuilder.Sql(@"
                CREATE FUNCTION sef.audit_events_write_once() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'sef.audit_events is write-once: % is not allowed', TG_OP
                        USING ERRCODE = 'integrity_constraint_violation';
                END;
                $$ LANGUAGE plpgsql;");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_sef_audit_events_write_once
                BEFORE UPDATE OR DELETE ON sef.audit_events
                FOR EACH ROW EXECUTE FUNCTION sef.audit_events_write_once();");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_sef_audit_events_no_truncate
                BEFORE TRUNCATE ON sef.audit_events
                FOR EACH STATEMENT EXECUTE FUNCTION sef.audit_events_write_once();");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_sef_audit_events_no_truncate ON sef.audit_events;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_sef_audit_events_write_once ON sef.audit_events;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS sef.audit_events_write_once();");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_sef_register_certificates_no_truncate ON sef.register_certificates;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_sef_register_certificates_write_once ON sef.register_certificates;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS sef.register_certificates_write_once();");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_sef_coupons_no_truncate ON sef.coupons;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS sef.coupons_no_truncate();");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_sef_coupons_write_once ON sef.coupons;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS sef.coupons_write_once();");

            migrationBuilder.DropTable(
                name: "api_credentials",
                schema: "sef");

            migrationBuilder.DropTable(
                name: "audit_events",
                schema: "sef");

            migrationBuilder.DropTable(
                name: "coupons",
                schema: "sef");

            migrationBuilder.DropTable(
                name: "register_certificates",
                schema: "sef");

            migrationBuilder.DropTable(
                name: "transmission_log",
                schema: "sef");

            migrationBuilder.DropTable(
                name: "registers",
                schema: "sef");
        }
    }
}
