using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Pako.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddStockSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "sync_homes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    MachineName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    PairedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastClockUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ClockSkewMs = table.Column<long>(type: "bigint", nullable: true),
                    UnsentEvents = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    OldestUnsentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FiscalPending = table.Column<int>(type: "integer", nullable: true),
                    FiscalPast24h = table.Column<int>(type: "integer", nullable: true),
                    FiscalPast36h = table.Column<int>(type: "integer", nullable: true),
                    FiscalOverdue = table.Column<int>(type: "integer", nullable: true),
                    FiscalRejected = table.Column<int>(type: "integer", nullable: true),
                    AppVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    HeldMasterRows = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    OfflineAfterHours = table.Column<int>(type: "integer", nullable: false, defaultValue: 6),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CurrentEpochId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastAppliedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NotifiedOffline = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    NotifiedClockSkew = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    NotifiedUnsentOld = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    NotifiedFiscalAttention = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_homes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_sync_homes_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sync_id_map",
                columns: table => new
                {
                    EntityType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    LocalId = table.Column<Guid>(type: "uuid", nullable: false),
                    CloudId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_id_map", x => new { x.EntityType, x.LocalId });
                });

            migrationBuilder.CreateTable(
                name: "sync_link",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    CloudCompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    LocalCompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    CloudUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    CurrentEpochId = table.Column<Guid>(type: "uuid", nullable: true),
                    EpochAnnounced = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    NextSeq = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    NewEpochReason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MasterCursor = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    HeldMasterItems = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    LastAckAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    FailureCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastHeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastCheckpointOn = table.Column<DateOnly>(type: "date", nullable: true),
                    PairedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_link", x => x.Id);
                    table.CheckConstraint("CK_sync_link_single_row", "\"Id\" = 1");
                });

            migrationBuilder.CreateTable(
                name: "sync_master_changes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    EntityType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EntityId = table.Column<Guid>(type: "uuid", nullable: false),
                    Xid = table.Column<ulong>(type: "xid8", nullable: false, defaultValueSql: "pg_current_xact_id()"),
                    ChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_master_changes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_sync_master_changes_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sync_outbox",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    EventId = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Payload = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EpochId = table.Column<Guid>(type: "uuid", nullable: true),
                    Seq = table.Column<long>(type: "bigint", nullable: true),
                    SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SupersededAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_outbox", x => x.Id);
                    table.ForeignKey(
                        name: "FK_sync_outbox_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "warehouse_homes",
                columns: table => new
                {
                    WarehouseId = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    AssignedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_warehouse_homes", x => x.WarehouseId);
                    table.ForeignKey(
                        name: "FK_warehouse_homes_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_warehouse_homes_warehouses_WarehouseId",
                        column: x => x.WarehouseId,
                        principalTable: "warehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "home_transfers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceWarehouseId = table.Column<Guid>(type: "uuid", nullable: false),
                    DestinationWarehouseId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceHomeId = table.Column<Guid>(type: "uuid", nullable: true),
                    DestinationHomeId = table.Column<Guid>(type: "uuid", nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    RequestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ApprovedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ApprovedByHomeId = table.Column<Guid>(type: "uuid", nullable: true),
                    ShippedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CancelledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CancelledByUserId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_home_transfers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_home_transfers_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_home_transfers_sync_homes_DestinationHomeId",
                        column: x => x.DestinationHomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_home_transfers_sync_homes_SourceHomeId",
                        column: x => x.SourceHomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_home_transfers_warehouses_DestinationWarehouseId",
                        column: x => x.DestinationWarehouseId,
                        principalTable: "warehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_home_transfers_warehouses_SourceWarehouseId",
                        column: x => x.SourceWarehouseId,
                        principalTable: "warehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "mirror_fiscal_coupons",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegisterId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchNumber = table.Column<int>(type: "integer", nullable: false),
                    PosNumber = table.Column<int>(type: "integer", nullable: false),
                    CouponId = table.Column<long>(type: "bigint", nullable: false),
                    DailyNumber = table.Column<int>(type: "integer", nullable: false),
                    Type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ReferenceCouponId = table.Column<long>(type: "bigint", nullable: true),
                    VerificationNo = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    IssuedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    PosCouponDetails = table.Column<string>(type: "text", nullable: false),
                    Signature = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    QrCode = table.Column<string>(type: "text", nullable: false),
                    AtkStatus = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AtkTransactionNo = table.Column<decimal>(type: "numeric(20,0)", nullable: true),
                    AtkError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mirror_fiscal_coupons", x => x.Id);
                    table.ForeignKey(
                        name: "FK_mirror_fiscal_coupons_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_mirror_fiscal_coupons_sync_homes_HomeId",
                        column: x => x.HomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "mirror_stock_balances",
                columns: table => new
                {
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uuid", nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    LotKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Quantity = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    AsOfSeq = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mirror_stock_balances", x => new { x.HomeId, x.WarehouseId, x.ItemId, x.LotKey });
                    table.ForeignKey(
                        name: "FK_mirror_stock_balances_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_mirror_stock_balances_sync_homes_HomeId",
                        column: x => x.HomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "mirror_stock_moves",
                columns: table => new
                {
                    MoveId = table.Column<Guid>(type: "uuid", nullable: false),
                    WarehouseId = table.Column<Guid>(type: "uuid", nullable: false),
                    LotKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    EpochId = table.Column<Guid>(type: "uuid", nullable: false),
                    Seq = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    QuantityDelta = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SourceType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SourceId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reference = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mirror_stock_moves", x => new { x.MoveId, x.WarehouseId, x.LotKey });
                    table.ForeignKey(
                        name: "FK_mirror_stock_moves_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_mirror_stock_moves_sync_homes_HomeId",
                        column: x => x.HomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_discrepancies",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EpochId = table.Column<Guid>(type: "uuid", nullable: true),
                    WarehouseId = table.Column<Guid>(type: "uuid", nullable: true),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: true),
                    LotNumber = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    HomeQuantity = table.Column<decimal>(type: "numeric(18,4)", nullable: true),
                    MirrorQuantity = table.Column<decimal>(type: "numeric(18,4)", nullable: true),
                    AsOfSeq = table.Column<long>(type: "bigint", nullable: true),
                    TransferId = table.Column<Guid>(type: "uuid", nullable: true),
                    Detail = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    DetectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AcknowledgedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AcknowledgedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    Note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_discrepancies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_sync_discrepancies_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_sync_discrepancies_sync_homes_HomeId",
                        column: x => x.HomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_home_credentials",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    MachineName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_home_credentials", x => x.Id);
                    table.ForeignKey(
                        name: "FK_sync_home_credentials_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_sync_home_credentials_sync_homes_HomeId",
                        column: x => x.HomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_home_epochs",
                columns: table => new
                {
                    EpochId = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    PreviousEpochId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OpenedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    AppliedThroughSeq = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    CloseReason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_home_epochs", x => x.EpochId);
                    table.ForeignKey(
                        name: "FK_sync_home_epochs_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_sync_home_epochs_sync_homes_HomeId",
                        column: x => x.HomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_pairing_codes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_pairing_codes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_sync_pairing_codes_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_sync_pairing_codes_sync_homes_HomeId",
                        column: x => x.HomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sync_received_events",
                columns: table => new
                {
                    HomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    EpochId = table.Column<Guid>(type: "uuid", nullable: false),
                    Seq = table.Column<long>(type: "bigint", nullable: false),
                    EventId = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PayloadHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AppliedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sync_received_events", x => new { x.HomeId, x.EpochId, x.Seq });
                    table.ForeignKey(
                        name: "FK_sync_received_events_companies_CompanyId",
                        column: x => x.CompanyId,
                        principalTable: "companies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_sync_received_events_sync_homes_HomeId",
                        column: x => x.HomeId,
                        principalTable: "sync_homes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "home_transfer_lines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TransferId = table.Column<Guid>(type: "uuid", nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    LotNumber = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Quantity = table.Column<decimal>(type: "numeric(18,4)", nullable: false),
                    ShippedQuantity = table.Column<decimal>(type: "numeric(18,4)", nullable: false, defaultValue: 0m),
                    ReceivedQuantity = table.Column<decimal>(type: "numeric(18,4)", nullable: false, defaultValue: 0m)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_home_transfer_lines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_home_transfer_lines_home_transfers_TransferId",
                        column: x => x.TransferId,
                        principalTable: "home_transfers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_home_transfer_lines_items_ItemId",
                        column: x => x.ItemId,
                        principalTable: "items",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_home_transfer_lines_ItemId",
                table: "home_transfer_lines",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_home_transfer_lines_TransferId",
                table: "home_transfer_lines",
                column: "TransferId");

            migrationBuilder.CreateIndex(
                name: "IX_home_transfers_CompanyId_State",
                table: "home_transfers",
                columns: new[] { "CompanyId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_home_transfers_DestinationHomeId_State",
                table: "home_transfers",
                columns: new[] { "DestinationHomeId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_home_transfers_DestinationWarehouseId",
                table: "home_transfers",
                column: "DestinationWarehouseId");

            migrationBuilder.CreateIndex(
                name: "IX_home_transfers_SourceHomeId_State",
                table: "home_transfers",
                columns: new[] { "SourceHomeId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_home_transfers_SourceWarehouseId",
                table: "home_transfers",
                column: "SourceWarehouseId");

            migrationBuilder.CreateIndex(
                name: "IX_mirror_fiscal_coupons_CompanyId_RegisterId_CouponId",
                table: "mirror_fiscal_coupons",
                columns: new[] { "CompanyId", "RegisterId", "CouponId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_mirror_fiscal_coupons_HomeId_IssuedAt",
                table: "mirror_fiscal_coupons",
                columns: new[] { "HomeId", "IssuedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_mirror_stock_balances_CompanyId_WarehouseId_ItemId",
                table: "mirror_stock_balances",
                columns: new[] { "CompanyId", "WarehouseId", "ItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_mirror_stock_moves_CompanyId_WarehouseId_ItemId_Date",
                table: "mirror_stock_moves",
                columns: new[] { "CompanyId", "WarehouseId", "ItemId", "Date" });

            migrationBuilder.CreateIndex(
                name: "IX_mirror_stock_moves_HomeId_EpochId_Seq",
                table: "mirror_stock_moves",
                columns: new[] { "HomeId", "EpochId", "Seq" });

            migrationBuilder.CreateIndex(
                name: "IX_sync_discrepancies_CompanyId_DetectedAt",
                table: "sync_discrepancies",
                columns: new[] { "CompanyId", "DetectedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_sync_discrepancies_HomeId_Kind_ItemId",
                table: "sync_discrepancies",
                columns: new[] { "HomeId", "Kind", "ItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_sync_home_credentials_CompanyId",
                table: "sync_home_credentials",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_sync_home_credentials_HomeId",
                table: "sync_home_credentials",
                column: "HomeId");

            migrationBuilder.CreateIndex(
                name: "IX_sync_home_credentials_TokenHash",
                table: "sync_home_credentials",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sync_home_epochs_CompanyId",
                table: "sync_home_epochs",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_sync_home_epochs_HomeId_OpenedAt",
                table: "sync_home_epochs",
                columns: new[] { "HomeId", "OpenedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_sync_homes_CompanyId",
                table: "sync_homes",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_sync_id_map_EntityType_CloudId",
                table: "sync_id_map",
                columns: new[] { "EntityType", "CloudId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sync_master_changes_CompanyId_Id",
                table: "sync_master_changes",
                columns: new[] { "CompanyId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_sync_outbox_CompanyId",
                table: "sync_outbox",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_sync_outbox_EpochId_Seq",
                table: "sync_outbox",
                columns: new[] { "EpochId", "Seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sync_outbox_EventId",
                table: "sync_outbox",
                column: "EventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sync_outbox_unsequenced",
                table: "sync_outbox",
                column: "Id",
                filter: "\"Seq\" IS NULL AND \"SupersededAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_sync_pairing_codes_CodeHash",
                table: "sync_pairing_codes",
                column: "CodeHash");

            migrationBuilder.CreateIndex(
                name: "IX_sync_pairing_codes_CompanyId",
                table: "sync_pairing_codes",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_sync_pairing_codes_HomeId",
                table: "sync_pairing_codes",
                column: "HomeId");

            migrationBuilder.CreateIndex(
                name: "IX_sync_received_events_CompanyId",
                table: "sync_received_events",
                column: "CompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_sync_received_events_EventId",
                table: "sync_received_events",
                column: "EventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_warehouse_homes_CompanyId_HomeId",
                table: "warehouse_homes",
                columns: new[] { "CompanyId", "HomeId" });

            migrationBuilder.Sql(@"
                CREATE FUNCTION mirror_fiscal_coupons_write_once() RETURNS trigger AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'mirror_fiscal_coupons is write-once: DELETE is not allowed'
                            USING ERRCODE = 'integrity_constraint_violation';
                    END IF;
                    IF OLD.""Id"" IS DISTINCT FROM NEW.""Id"" OR
                       OLD.""CompanyId"" IS DISTINCT FROM NEW.""CompanyId"" OR
                       OLD.""HomeId"" IS DISTINCT FROM NEW.""HomeId"" OR
                       OLD.""RegisterId"" IS DISTINCT FROM NEW.""RegisterId"" OR
                       OLD.""BranchNumber"" IS DISTINCT FROM NEW.""BranchNumber"" OR
                       OLD.""PosNumber"" IS DISTINCT FROM NEW.""PosNumber"" OR
                       OLD.""CouponId"" IS DISTINCT FROM NEW.""CouponId"" OR
                       OLD.""DailyNumber"" IS DISTINCT FROM NEW.""DailyNumber"" OR
                       OLD.""Type"" IS DISTINCT FROM NEW.""Type"" OR
                       OLD.""ReferenceCouponId"" IS DISTINCT FROM NEW.""ReferenceCouponId"" OR
                       OLD.""VerificationNo"" IS DISTINCT FROM NEW.""VerificationNo"" OR
                       OLD.""IssuedAt"" IS DISTINCT FROM NEW.""IssuedAt"" OR
                       OLD.""PosCouponDetails"" IS DISTINCT FROM NEW.""PosCouponDetails"" OR
                       OLD.""Signature"" IS DISTINCT FROM NEW.""Signature"" OR
                       OLD.""QrCode"" IS DISTINCT FROM NEW.""QrCode"" OR
                       OLD.""ReceivedAt"" IS DISTINCT FROM NEW.""ReceivedAt"" THEN
                        RAISE EXCEPTION 'mirror_fiscal_coupons is write-once: the signed fields cannot be changed'
                            USING ERRCODE = 'integrity_constraint_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;");

            migrationBuilder.Sql(@"
                CREATE TRIGGER trg_mirror_fiscal_coupons_write_once
                BEFORE UPDATE OR DELETE ON mirror_fiscal_coupons
                FOR EACH ROW EXECUTE FUNCTION mirror_fiscal_coupons_write_once();");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_mirror_fiscal_coupons_write_once ON mirror_fiscal_coupons;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS mirror_fiscal_coupons_write_once();");

            migrationBuilder.DropTable(
                name: "home_transfer_lines");

            migrationBuilder.DropTable(
                name: "mirror_fiscal_coupons");

            migrationBuilder.DropTable(
                name: "mirror_stock_balances");

            migrationBuilder.DropTable(
                name: "mirror_stock_moves");

            migrationBuilder.DropTable(
                name: "sync_discrepancies");

            migrationBuilder.DropTable(
                name: "sync_home_credentials");

            migrationBuilder.DropTable(
                name: "sync_home_epochs");

            migrationBuilder.DropTable(
                name: "sync_id_map");

            migrationBuilder.DropTable(
                name: "sync_link");

            migrationBuilder.DropTable(
                name: "sync_master_changes");

            migrationBuilder.DropTable(
                name: "sync_outbox");

            migrationBuilder.DropTable(
                name: "sync_pairing_codes");

            migrationBuilder.DropTable(
                name: "sync_received_events");

            migrationBuilder.DropTable(
                name: "warehouse_homes");

            migrationBuilder.DropTable(
                name: "home_transfers");

            migrationBuilder.DropTable(
                name: "sync_homes");
        }
    }
}
