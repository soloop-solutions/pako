using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sef.Cloud.Data.Migrations
{
    /// <inheritdoc />
    public partial class SefAuditEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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
                    Detail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit_events", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_TenantId_At",
                schema: "sef",
                table: "audit_events",
                columns: new[] { "TenantId", "At" });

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

            migrationBuilder.DropTable(
                name: "audit_events",
                schema: "sef");
        }
    }
}
