using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pako.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AtkSecurityHardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "pos_register_certificate_history",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegisterId = table.Column<Guid>(type: "uuid", nullable: false),
                    CertificatePem = table.Column<string>(type: "text", nullable: false),
                    CertificateThumbprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CertificateNotAfter = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReplacedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReplacedByUserId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pos_register_certificate_history", x => x.Id);
                    table.ForeignKey(
                        name: "FK_pos_register_certificate_history_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_pos_register_certificate_history_pos_registers_RegisterId",
                        column: x => x.RegisterId,
                        principalTable: "pos_registers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_pos_register_certificate_history_CompanyId_RegisterId_Repla~",
                table: "pos_register_certificate_history",
                columns: new[] { "CompanyId", "RegisterId", "ReplacedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_pos_register_certificate_history_RegisterId",
                table: "pos_register_certificate_history",
                column: "RegisterId");

            migrationBuilder.Sql(@"
                CREATE FUNCTION fiscal_documents_write_once() RETURNS trigger AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'fiscal_documents is write-once: DELETE is not allowed'
                            USING ERRCODE = 'integrity_constraint_violation';
                    END IF;
                    IF OLD.""Id"" IS DISTINCT FROM NEW.""Id"" OR
                       OLD.""CompanyId"" IS DISTINCT FROM NEW.""CompanyId"" OR
                       OLD.""RegisterId"" IS DISTINCT FROM NEW.""RegisterId"" OR
                       OLD.""OrderId"" IS DISTINCT FROM NEW.""OrderId"" OR
                       OLD.""Type"" IS DISTINCT FROM NEW.""Type"" OR
                       OLD.""CouponId"" IS DISTINCT FROM NEW.""CouponId"" OR
                       OLD.""DailyNumber"" IS DISTINCT FROM NEW.""DailyNumber"" OR
                       OLD.""ReferenceCouponId"" IS DISTINCT FROM NEW.""ReferenceCouponId"" OR
                       OLD.""VerificationNo"" IS DISTINCT FROM NEW.""VerificationNo"" OR
                       OLD.""IssuedAt"" IS DISTINCT FROM NEW.""IssuedAt"" OR
                       OLD.""PosCouponDetails"" IS DISTINCT FROM NEW.""PosCouponDetails"" OR
                       OLD.""Signature"" IS DISTINCT FROM NEW.""Signature"" OR
                       OLD.""QrCode"" IS DISTINCT FROM NEW.""QrCode"" OR
                       OLD.""CreatedAt"" IS DISTINCT FROM NEW.""CreatedAt"" THEN
                        RAISE EXCEPTION 'fiscal_documents is write-once: the signed fields cannot be changed'
                            USING ERRCODE = 'integrity_constraint_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_fiscal_documents_write_once
                BEFORE UPDATE OR DELETE ON fiscal_documents
                FOR EACH ROW EXECUTE FUNCTION fiscal_documents_write_once();");

            migrationBuilder.Sql(@"
                CREATE FUNCTION fiscal_tables_no_truncate() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION '% is protected: TRUNCATE is not allowed', TG_TABLE_NAME
                        USING ERRCODE = 'integrity_constraint_violation';
                END;
                $$ LANGUAGE plpgsql;");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_fiscal_documents_no_truncate
                BEFORE TRUNCATE ON fiscal_documents
                FOR EACH STATEMENT EXECUTE FUNCTION fiscal_tables_no_truncate();");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_audit_entries_no_truncate
                BEFORE TRUNCATE ON audit_entries
                FOR EACH STATEMENT EXECUTE FUNCTION fiscal_tables_no_truncate();");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_pos_register_certificate_history_no_truncate
                BEFORE TRUNCATE ON pos_register_certificate_history
                FOR EACH STATEMENT EXECUTE FUNCTION fiscal_tables_no_truncate();");

            migrationBuilder.Sql(@"
                CREATE FUNCTION pos_register_certificate_history_write_once() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'pos_register_certificate_history is write-once: % is not allowed', TG_OP
                        USING ERRCODE = 'integrity_constraint_violation';
                END;
                $$ LANGUAGE plpgsql;");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_pos_register_certificate_history_write_once
                BEFORE UPDATE OR DELETE ON pos_register_certificate_history
                FOR EACH ROW EXECUTE FUNCTION pos_register_certificate_history_write_once();");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_pos_register_certificate_history_write_once ON pos_register_certificate_history;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS pos_register_certificate_history_write_once();");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_pos_register_certificate_history_no_truncate ON pos_register_certificate_history;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_audit_entries_no_truncate ON audit_entries;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_fiscal_documents_no_truncate ON fiscal_documents;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS fiscal_tables_no_truncate();");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_fiscal_documents_write_once ON fiscal_documents;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS fiscal_documents_write_once();");

            migrationBuilder.DropTable(
                name: "pos_register_certificate_history");
        }
    }
}
