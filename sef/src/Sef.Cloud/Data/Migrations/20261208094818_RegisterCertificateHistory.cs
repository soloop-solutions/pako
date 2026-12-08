using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sef.Cloud.Data.Migrations
{
    /// <inheritdoc />
    public partial class RegisterCertificateHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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
                name: "IX_register_certificates_RegisterId",
                schema: "sef",
                table: "register_certificates",
                column: "RegisterId");

            migrationBuilder.CreateIndex(
                name: "IX_register_certificates_TenantId_RegisterId_ReplacedAt",
                schema: "sef",
                table: "register_certificates",
                columns: new[] { "TenantId", "RegisterId", "ReplacedAt" });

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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_sef_register_certificates_no_truncate ON sef.register_certificates;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_sef_register_certificates_write_once ON sef.register_certificates;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS sef.register_certificates_write_once();");

            migrationBuilder.DropTable(
                name: "register_certificates",
                schema: "sef");
        }
    }
}
