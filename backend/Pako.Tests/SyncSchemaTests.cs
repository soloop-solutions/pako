using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Tests;

[Collection(SyncXminCollection.Name)]
public class SyncSchemaTests
{
    private static async Task<(PakoDbContext Db, Guid CompanyId)> SeedAsync()
    {
        var db = await PostgresTestDatabase.CreateAsync();
        var company = new Company { Id = Guid.NewGuid(), Name = "Sync Co" };
        db.Companies.Add(company);
        await db.SaveChangesAsync();
        return (db, company.Id);
    }

    private static async Task<SyncHome> AddHomeAsync(PakoDbContext db, Guid companyId)
    {
        var home = new SyncHome { Id = Guid.NewGuid(), CompanyId = companyId, Name = "Shop 1", CreatedAt = DateTimeOffset.UtcNow };
        db.SyncHomes.Add(home);
        await db.SaveChangesAsync();
        return home;
    }

    private static MirrorFiscalCoupon Coupon(Guid companyId, Guid homeId) => new()
    {
        Id = Guid.NewGuid(),
        CompanyId = companyId,
        HomeId = homeId,
        RegisterId = Guid.NewGuid(),
        BranchNumber = 1,
        PosNumber = 2,
        CouponId = 1001,
        DailyNumber = 1,
        Type = "Sale",
        VerificationNo = "ABC123",
        IssuedAt = DateTimeOffset.UtcNow,
        PosCouponDetails = "details",
        Signature = "sig",
        QrCode = "qr",
        AtkStatus = "SefManaged",
        ReceivedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task Model_NoPendingChanges()
    {
        var (db, _) = await SeedAsync();
        await using var _db = db;
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task Enums_CarryEveryNamedValue()
    {
        Assert.Equal(
            new[] { "StockPosted", "CouponIssued", "CouponStatus", "Checkpoint", "Rebase", "TransferEvent" },
            Enum.GetNames<SyncEventKind>());
        Assert.Equal(
            new[] { "CheckpointMismatch", "RestoreRebase", "TransferQuantity", "CouponMissingOnHome", "UnmappedItem", "CouponMismatch", "WarehouseNotHomedHere", "SequenceConflict" },
            Enum.GetNames<DiscrepancyKind>());
        Assert.Equal(
            new[] { "Requested", "Approved", "Shipped", "Received", "Cancelled" },
            Enum.GetNames<HomeTransferState>());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ReceivedEvents_DuplicateSeq_UniqueViolation()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var home = await AddHomeAsync(db, companyId);
        var epochId = Guid.NewGuid();
        SyncReceivedEvent Event() => new()
        {
            HomeId = home.Id,
            EpochId = epochId,
            Seq = 1,
            EventId = Guid.NewGuid(),
            CompanyId = companyId,
            Kind = SyncEventKind.StockPosted,
            PayloadHash = "hash",
            ReceivedAt = DateTimeOffset.UtcNow,
        };
        db.SyncReceivedEvents.Add(Event());
        await db.SaveChangesAsync();

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        other.SyncReceivedEvents.Add(Event());
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public async Task ReceivedEvents_DuplicateEventId_UniqueViolation()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var home = await AddHomeAsync(db, companyId);
        var eventId = Guid.NewGuid();
        SyncReceivedEvent Event(long seq) => new()
        {
            HomeId = home.Id,
            EpochId = Guid.NewGuid(),
            Seq = seq,
            EventId = eventId,
            CompanyId = companyId,
            Kind = SyncEventKind.StockPosted,
            PayloadHash = "hash",
            ReceivedAt = DateTimeOffset.UtcNow,
        };
        db.SyncReceivedEvents.Add(Event(1));
        await db.SaveChangesAsync();

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        other.SyncReceivedEvents.Add(Event(2));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Theory]
    [InlineData("\"Signature\" = 'tampered'")]
    [InlineData("\"QrCode\" = 'tampered'")]
    [InlineData("\"PosCouponDetails\" = 'tampered'")]
    [InlineData("\"CouponId\" = 2002")]
    [InlineData("\"IssuedAt\" = \"IssuedAt\" + interval '1 hour'")]
    [InlineData("\"RegisterId\" = gen_random_uuid()")]
    [InlineData("\"HomeId\" = gen_random_uuid()")]
    [InlineData("\"Type\" = 'Return'")]
    public async Task MirrorCoupon_SignedColumnUpdate_Refused(string assignment)
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var home = await AddHomeAsync(db, companyId);
        var coupon = Coupon(companyId, home.Id);
        db.MirrorFiscalCoupons.Add(coupon);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync($"UPDATE mirror_fiscal_coupons SET {assignment} WHERE \"Id\" = {{0}}", coupon.Id));
        Assert.Contains("write-once", ex.MessageText);
    }

    [Fact]
    public async Task MirrorCoupon_Delete_Refused()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var home = await AddHomeAsync(db, companyId);
        var coupon = Coupon(companyId, home.Id);
        db.MirrorFiscalCoupons.Add(coupon);
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync("DELETE FROM mirror_fiscal_coupons WHERE \"Id\" = {0}", coupon.Id));
        Assert.Contains("write-once", ex.MessageText);
        Assert.Equal(1, await db.MirrorFiscalCoupons.CountAsync());
    }

    [Fact]
    public async Task MirrorCoupon_StatusUpdate_Allowed()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var home = await AddHomeAsync(db, companyId);
        var coupon = Coupon(companyId, home.Id);
        db.MirrorFiscalCoupons.Add(coupon);
        await db.SaveChangesAsync();

        coupon.AtkStatus = "Accepted";
        coupon.AtkTransactionNo = 987654321;
        coupon.AtkError = null;
        coupon.SentAt = DateTimeOffset.UtcNow;
        coupon.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        var stored = await other.MirrorFiscalCoupons.SingleAsync();
        Assert.Equal("Accepted", stored.AtkStatus);
        Assert.Equal(987654321UL, stored.AtkTransactionNo);
    }

    [Fact]
    public async Task MirrorCoupon_SameCompanyRegisterCoupon_UniqueViolation()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var home = await AddHomeAsync(db, companyId);
        var first = Coupon(companyId, home.Id);
        db.MirrorFiscalCoupons.Add(first);
        await db.SaveChangesAsync();

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        var second = Coupon(companyId, home.Id);
        second.RegisterId = first.RegisterId;
        other.MirrorFiscalCoupons.Add(second);
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public async Task MasterChange_XidDefaulted()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var change = new SyncMasterChange { CompanyId = companyId, EntityType = "Item", EntityId = Guid.NewGuid(), ChangedAt = DateTimeOffset.UtcNow };
        db.SyncMasterChanges.Add(change);
        await db.SaveChangesAsync();

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        var stored = await other.SyncMasterChanges.SingleAsync();
        Assert.True(stored.Id > 0);
        Assert.True(stored.Xid > 0);
        var type = await other.Database
            .SqlQueryRaw<string>("SELECT pg_typeof(\"Xid\")::text AS \"Value\" FROM sync_master_changes")
            .SingleAsync();
        Assert.Equal("xid8", type);
        var belowXmin = await other.Database
            .SqlQueryRaw<bool>("SELECT \"Xid\" < pg_snapshot_xmin(pg_current_snapshot()) AS \"Value\" FROM sync_master_changes")
            .SingleAsync();
        Assert.True(belowXmin);
    }

    [Fact]
    public async Task SyncLink_SecondRow_Refused()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        SyncLink Link(int id) => new()
        {
            Id = id,
            HomeId = Guid.NewGuid(),
            CloudCompanyId = Guid.NewGuid(),
            LocalCompanyId = companyId,
            CloudUrl = "https://cloud.example",
            PairedAt = DateTimeOffset.UtcNow,
        };
        db.SyncLinks.Add(Link(1));
        await db.SaveChangesAsync();

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        other.SyncLinks.Add(Link(2));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public async Task SyncLink_Defaults_HeldMasterItemsEmptyArray_NextSeqOne()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO sync_link (\"Id\", \"HomeId\", \"CloudCompanyId\", \"LocalCompanyId\", \"CloudUrl\", \"PairedAt\") VALUES (1, {0}, {1}, {2}, 'https://cloud.example', now())",
            Guid.NewGuid(), Guid.NewGuid(), companyId);

        var held = await db.Database
            .SqlQueryRaw<string>("SELECT \"HeldMasterItems\"::text AS \"Value\" FROM sync_link")
            .SingleAsync();
        Assert.Equal("[]", held);
        var link = await db.SyncLinks.SingleAsync();
        Assert.Equal(1, link.NextSeq);
        Assert.Equal(0, link.MasterCursor);
        Assert.False(link.EpochAnnounced);
        Assert.Equal("[]", link.HeldMasterItems);
    }

    [Fact]
    public async Task Outbox_SameEpochSeqTwice_UniqueViolation_UnsequencedRowsFree()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var epochId = Guid.NewGuid();
        SyncOutboxRow Row(Guid? epoch, long? seq) => new()
        {
            EventId = Guid.NewGuid(),
            CompanyId = companyId,
            Kind = SyncEventKind.StockPosted,
            Payload = "{\"v\":1}",
            CreatedAt = DateTimeOffset.UtcNow,
            EpochId = epoch,
            Seq = seq,
        };
        db.SyncOutbox.AddRange(Row(null, null), Row(null, null), Row(epochId, 1));
        await db.SaveChangesAsync();
        Assert.Equal(3, await db.SyncOutbox.CountAsync());

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        other.SyncOutbox.Add(Row(epochId, 1));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public async Task Outbox_UnsequencedPartialIndex_Exists()
    {
        var (db, _) = await SeedAsync();
        await using var _db = db;
        var defs = await db.Database
            .SqlQueryRaw<string>("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'sync_outbox' AND schemaname = current_schema()")
            .ToListAsync();
        Assert.Contains(defs, d => d.Contains("(\"Id\")") && d.Contains("\"Seq\" IS NULL") && d.Contains("\"SupersededAt\" IS NULL"));
    }

    [Fact]
    public async Task MirrorMoves_SameMoveTwoWarehousesAndLots_AllStored()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var home = await AddHomeAsync(db, companyId);
        var moveId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var source = Guid.NewGuid();
        var destination = Guid.NewGuid();
        MirrorStockMove Line(Guid warehouseId, string lotKey, decimal delta) => new()
        {
            MoveId = moveId,
            WarehouseId = warehouseId,
            LotKey = lotKey,
            CompanyId = companyId,
            HomeId = home.Id,
            EpochId = Guid.NewGuid(),
            Seq = 1,
            ItemId = itemId,
            Date = new DateOnly(2026, 12, 8),
            QuantityDelta = delta,
            Kind = "Transfer",
            SourceType = "StockDocument",
            SourceId = Guid.NewGuid(),
            Reference = "TR-0001",
        };
        db.MirrorStockMoves.Add(Line(source, "", -2.5m));
        await db.SaveChangesAsync();
        db.MirrorStockMoves.Add(Line(destination, "", 2.5m));
        await db.SaveChangesAsync();
        db.MirrorStockMoves.Add(Line(destination, "LOT-7", 1.1234m));
        await db.SaveChangesAsync();

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        var rows = await other.MirrorStockMoves.Where(m => m.MoveId == moveId).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(1.1234m, rows.Single(r => r.LotKey == "LOT-7").QuantityDelta);
    }

    [Fact]
    public async Task MirrorMoves_SameMoveWarehouseLotTwice_UniqueViolation()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var home = await AddHomeAsync(db, companyId);
        var moveId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        MirrorStockMove Line() => new()
        {
            MoveId = moveId,
            WarehouseId = warehouseId,
            LotKey = "",
            CompanyId = companyId,
            HomeId = home.Id,
            EpochId = Guid.NewGuid(),
            Seq = 1,
            ItemId = Guid.NewGuid(),
            Date = new DateOnly(2026, 12, 8),
            QuantityDelta = 1m,
            Kind = "Issue",
            SourceType = "Pos",
        };
        db.MirrorStockMoves.Add(Line());
        await db.SaveChangesAsync();

        var inserted = await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO mirror_stock_moves (\"MoveId\", \"WarehouseId\", \"LotKey\", \"CompanyId\", \"HomeId\", \"EpochId\", \"Seq\", \"ItemId\", \"Date\", \"QuantityDelta\", \"Kind\", \"SourceType\") " +
            "VALUES ({0}, {1}, '', {2}, {3}, gen_random_uuid(), 2, gen_random_uuid(), DATE '2026-12-08', 1, 'Issue', 'Pos') ON CONFLICT DO NOTHING",
            moveId, warehouseId, companyId, home.Id);
        Assert.Equal(0, inserted);

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        other.MirrorStockMoves.Add(Line());
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public async Task MirrorBalances_KeyedByHomeWarehouseItemLot()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var home = await AddHomeAsync(db, companyId);
        var warehouseId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        MirrorStockBalance Balance(string lotKey) => new()
        {
            HomeId = home.Id,
            WarehouseId = warehouseId,
            ItemId = itemId,
            LotKey = lotKey,
            CompanyId = companyId,
            Quantity = 3m,
            AsOfSeq = 1,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.MirrorStockBalances.AddRange(Balance(""), Balance("LOT-1"));
        await db.SaveChangesAsync();

        await using var other = PostgresTestDatabase.CreateAdditionalContext(db);
        other.MirrorStockBalances.Add(Balance(""));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public async Task WarehouseHomes_HomeIdWithoutSyncHome_Allowed()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        var warehouse = new Warehouse { Id = Guid.NewGuid(), CompanyId = companyId, Code = "W1", Name = "Main" };
        db.Warehouses.Add(warehouse);
        await db.SaveChangesAsync();

        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouse.Id, CompanyId = companyId, HomeId = Guid.NewGuid(), AssignedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        Assert.Equal(0, await db.SyncHomes.CountAsync());
        Assert.Equal(1, await db.WarehouseHomes.CountAsync());
    }

    [Fact]
    public async Task WarehouseHomes_UnknownWarehouse_ForeignKeyViolation()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = Guid.NewGuid(), CompanyId = companyId, HomeId = Guid.NewGuid(), AssignedAt = DateTimeOffset.UtcNow });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public async Task IdMap_UniquePerDirection()
    {
        var (db, _) = await SeedAsync();
        await using var _db = db;
        var localId = Guid.NewGuid();
        var cloudId = Guid.NewGuid();
        db.SyncIdMaps.Add(new SyncIdMap { EntityType = "Item", LocalId = localId, CloudId = cloudId, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        await using (var sameLocal = PostgresTestDatabase.CreateAdditionalContext(db))
        {
            sameLocal.SyncIdMaps.Add(new SyncIdMap { EntityType = "Item", LocalId = localId, CloudId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => sameLocal.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
        }

        await using (var sameCloud = PostgresTestDatabase.CreateAdditionalContext(db))
        {
            sameCloud.SyncIdMaps.Add(new SyncIdMap { EntityType = "Item", LocalId = Guid.NewGuid(), CloudId = cloudId, CreatedAt = DateTimeOffset.UtcNow });
            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => sameCloud.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
        }

        await using var otherType = PostgresTestDatabase.CreateAdditionalContext(db);
        otherType.SyncIdMaps.Add(new SyncIdMap { EntityType = "Warehouse", LocalId = localId, CloudId = cloudId, CreatedAt = DateTimeOffset.UtcNow });
        await otherType.SaveChangesAsync();
    }

    [Fact]
    public async Task HomeDefaults_OfflineAfterSixHours_TransferLinesCascade()
    {
        var (db, companyId) = await SeedAsync();
        await using var _db = db;
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO sync_homes (\"Id\", \"CompanyId\", \"Name\", \"CreatedAt\") VALUES ({0}, {1}, 'Shop', now())",
            Guid.NewGuid(), companyId);
        var home = await db.SyncHomes.SingleAsync();
        Assert.Equal(6, home.OfflineAfterHours);

        var source = new Warehouse { Id = Guid.NewGuid(), CompanyId = companyId, Code = "S", Name = "Source" };
        var destination = new Warehouse { Id = Guid.NewGuid(), CompanyId = companyId, Code = "D", Name = "Destination" };
        var item = new Item { Id = Guid.NewGuid(), CompanyId = companyId, Code = 1, Name = "Thing", Unit = "pcs" };
        db.Warehouses.AddRange(source, destination);
        db.Items.Add(item);
        var transfer = new HomeTransfer
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            SourceWarehouseId = source.Id,
            DestinationWarehouseId = destination.Id,
            SourceHomeId = home.Id,
            State = HomeTransferState.Requested,
            RequestedAt = DateTimeOffset.UtcNow,
            Lines = { new HomeTransferLine { Id = Guid.NewGuid(), ItemId = item.Id, Quantity = 4.5m } },
        };
        db.HomeTransfers.Add(transfer);
        await db.SaveChangesAsync();

        var state = await db.Database
            .SqlQueryRaw<string>("SELECT \"State\" AS \"Value\" FROM home_transfers")
            .SingleAsync();
        Assert.Equal("Requested", state);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM home_transfers");
        Assert.Equal(0, await db.HomeTransferLines.CountAsync());
    }
}
