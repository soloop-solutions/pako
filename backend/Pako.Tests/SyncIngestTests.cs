using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Tests;

public sealed class SyncIngestTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly DateOnly Day = new(2026, 12, 9);

    private sealed record Home(Guid Id, Guid CompanyId, Guid Warehouse, Guid Warehouse2, HttpClient Client);

    private string _connectionString = null!;
    private WebApplicationFactory<Program> _host = null!;
    private Home _a = null!;
    private Home _b = null!;
    private Home _other = null!;
    private Guid _cloudWarehouse;

    public async Task InitializeAsync()
    {
        await using (var db = await PostgresTestDatabase.CreateAsync())
        {
            _connectionString = db.Database.GetConnectionString()!;
        }

        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UsePakoTesting();
            b.UseSetting("ConnectionStrings:Default", _connectionString);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("BackgroundJobs:Enabled", "false");
        });

        var company = await CompanyAsync();
        _a = await HomeAsync(company, "A");
        _b = await HomeAsync(company, "B");
        _other = await HomeAsync(await CompanyAsync(), "O");
        _cloudWarehouse = await WarehouseAsync(company, "CLOUD", null);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private PakoDbContext Db() => new(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_connectionString).Options);

    private async Task<Guid> CompanyAsync()
    {
        await using var db = Db();
        var company = new Company { Id = Guid.NewGuid(), Name = "Sync Co" };
        db.Companies.Add(company);
        await db.SaveChangesAsync();
        return company.Id;
    }

    private async Task<Guid> WarehouseAsync(Guid companyId, string code, Guid? homeId)
    {
        await using var db = Db();
        var warehouse = new Warehouse { Id = Guid.NewGuid(), CompanyId = companyId, Code = code, Name = code };
        db.Warehouses.Add(warehouse);
        await db.SaveChangesAsync();
        if (homeId is { } home)
        {
            db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouse.Id, CompanyId = companyId, HomeId = home, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        return warehouse.Id;
    }

    private async Task<Home> HomeAsync(Guid companyId, string name)
    {
        var (token, hash) = HomeTokens.Generate();
        var homeId = Guid.NewGuid();
        await using (var db = Db())
        {
            db.SyncHomes.Add(new SyncHome { Id = homeId, CompanyId = companyId, Name = name, CreatedAt = DateTimeOffset.UtcNow });
            db.SyncHomeCredentials.Add(new SyncHomeCredential
            {
                Id = HomeTokens.CredentialId(token), CompanyId = companyId, HomeId = homeId, TokenHash = hash, CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Home(homeId, companyId, await WarehouseAsync(companyId, name + "1", homeId), await WarehouseAsync(companyId, name + "2", homeId), client);
    }

    private static async Task<Guid> AnnounceAsync(Home home, Guid? previous = null)
    {
        var epochId = Guid.CreateVersion7();
        var response = await home.Client.PostAsJsonAsync("/api/sync/epochs", new OpenEpochRequest(epochId, previous, "first"));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return epochId;
    }

    private static SyncEventDto Event(long seq, SyncEventKind kind, object payload, Guid? eventId = null) =>
        new(eventId ?? Guid.CreateVersion7(), seq, kind.ToString(), DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(payload, Web));

    private static SyncEventDto Raw(long seq, string kind, string payload) =>
        new(Guid.CreateVersion7(), seq, kind, DateTimeOffset.UtcNow, JsonDocument.Parse(payload).RootElement.Clone());

    private static SyncEventDto Posted(long seq, params MoveLine[] lines) =>
        Event(seq, SyncEventKind.StockPosted, new StockPostedPayload(1, "StockDocument", Guid.NewGuid(), "SD-1", Day, lines));

    private static MoveLine Line(Guid warehouseId, Guid itemId, decimal delta, string lot = "", Guid? moveId = null) =>
        new(moveId ?? Guid.CreateVersion7(), itemId, warehouseId, lot, delta, "Receipt");

    private static SyncEventDto Rebase(long seq, Guid? previous, params RebaseBalance[] balances) =>
        Event(seq, SyncEventKind.Rebase, new RebasePayload(1, previous, "witness-ahead", balances));

    private static CouponIssuedPayload Coupon(Guid registerId, long couponId, string signature = "sig-1") =>
        new(1, registerId, 1, 2, couponId, 7, "Sale", null, "VER7", new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero), "{\"total\":5}", signature,
            "https://qr/7", "Pending");

    private static CouponStatusPayload Status(Guid registerId, long couponId, string status, ulong? transactionNo = null) =>
        new(1, registerId, couponId, status, transactionNo, null, DateTimeOffset.UtcNow);

    private static Task<HttpResponseMessage> SendAsync(Home home, Guid epochId, IEnumerable<SyncEventDto> events) =>
        home.Client.PostAsJsonAsync("/api/sync/events", new SyncEventsRequest(home.Id, epochId, events.ToList()), Web);

    private static async Task<SyncEventsResponse> PostAsync(Home home, Guid epochId, params SyncEventDto[] events)
    {
        var response = await SendAsync(home, epochId, events);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SyncEventsResponse>(Web))!;
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private async Task<decimal?> BalanceAsync(Guid homeId, Guid warehouseId, Guid itemId, string lot = "")
    {
        await using var db = Db();
        return await db.MirrorStockBalances
            .Where(b => b.HomeId == homeId && b.WarehouseId == warehouseId && b.ItemId == itemId && b.LotKey == lot)
            .Select(b => (decimal?)b.Quantity).SingleOrDefaultAsync();
    }

    private async Task<int> MoveCountAsync(Guid homeId)
    {
        await using var db = Db();
        return await db.MirrorStockMoves.CountAsync(m => m.HomeId == homeId);
    }

    private async Task<List<SyncDiscrepancy>> DiscrepanciesAsync(Guid homeId)
    {
        await using var db = Db();
        return await db.SyncDiscrepancies.Where(d => d.HomeId == homeId).ToListAsync();
    }

    private async Task<SyncHomeEpoch> EpochAsync(Guid epochId)
    {
        await using var db = Db();
        return await db.SyncHomeEpochs.SingleAsync(e => e.EpochId == epochId);
    }

    [Fact]
    public async Task Ingest_InOrder_AppliesMovesAndBalances()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();

        var response = await PostAsync(_a, epoch, Posted(1, Line(_a.Warehouse, item, 10)), Posted(2, Line(_a.Warehouse, item, -3)));

        Assert.Equal(new SyncEventsResponse(2, "Applied", null, null), response);
        Assert.Equal(7m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Equal(2, await MoveCountAsync(_a.Id));
        Assert.Equal(2, (await EpochAsync(epoch)).AppliedThroughSeq);
        await using var db = Db();
        var received = await db.SyncReceivedEvents.Where(e => e.EpochId == epoch).OrderBy(e => e.Seq).ToListAsync();
        Assert.Equal([1L, 2L], received.Select(e => e.Seq));
        Assert.All(received, e =>
        {
            Assert.Equal(SyncEventKind.StockPosted, e.Kind);
            Assert.Equal(64, e.PayloadHash.Length);
            Assert.NotNull(e.AppliedAt);
            Assert.Equal(_a.CompanyId, e.CompanyId);
        });
    }

    [Fact]
    public async Task Ingest_SameBatchTwice_AppliedOnce()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        SyncEventDto[] batch = [Posted(1, Line(_a.Warehouse, item, 4)), Posted(2, Line(_a.Warehouse, item, 6))];

        await PostAsync(_a, epoch, batch);
        var again = await PostAsync(_a, epoch, batch);

        Assert.Equal(new SyncEventsResponse(2, "Applied", null, null), again);
        Assert.Equal(10m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Equal(2, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_Gap_AnswersExpectedSeq_NothingApplied()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();

        var response = await PostAsync(_a, epoch, Posted(3, Line(_a.Warehouse, item, 4)), Posted(4, Line(_a.Warehouse, item, 1)));

        Assert.Equal(new SyncEventsResponse(0, "Gap", 1, null), response);
        Assert.Null(await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Equal(0, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_GapMidBatch_AppliesContiguousPrefix_AnswersGap()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();

        var response = await PostAsync(_a, epoch,
            Posted(1, Line(_a.Warehouse, item, 4)), Posted(2, Line(_a.Warehouse, item, 1)), Posted(4, Line(_a.Warehouse, item, 100)));

        Assert.Equal(new SyncEventsResponse(2, "Gap", 3, null), response);
        Assert.Equal(5m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Equal(2, (await EpochAsync(epoch)).AppliedThroughSeq);
    }

    [Fact]
    public async Task Ingest_SameSeqDifferentEventId_SequenceConflict()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        await PostAsync(_a, epoch, Posted(1, Line(_a.Warehouse, item, 4)));

        var response = await PostAsync(_a, epoch, Posted(2, Line(_a.Warehouse, item, 1)), Posted(1, Line(_a.Warehouse, item, 50)));

        Assert.Equal(new SyncEventsResponse(1, "SequenceConflict", null, null), response);
        Assert.Equal(4m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Equal(1, (await EpochAsync(epoch)).AppliedThroughSeq);
        var flagged = Assert.Single(await DiscrepanciesAsync(_a.Id));
        Assert.Equal(DiscrepancyKind.SequenceConflict, flagged.Kind);
        Assert.Equal(epoch, flagged.EpochId);
        Assert.Equal(1, flagged.AsOfSeq);
    }

    [Fact]
    public async Task Ingest_UnannouncedEpoch_EpochClosed()
    {
        var item = Guid.NewGuid();

        var response = await PostAsync(_a, Guid.CreateVersion7(), Posted(1, Line(_a.Warehouse, item, 4)));

        Assert.Equal(new SyncEventsResponse(0, "EpochClosed", null, null), response);
        Assert.Equal(0, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_LineInForeignWarehouse_Refused()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();

        var response = await PostAsync(_a, epoch,
            Posted(1, Line(_a.Warehouse, item, 4)), Posted(2, Line(_a.Warehouse, item, 1), Line(_b.Warehouse, item, 9)));

        Assert.Equal(new SyncEventsResponse(0, "Refused", null, "WarehouseNotHomedHere"), response);
        Assert.Equal(0, await MoveCountAsync(_a.Id));
        Assert.Null(await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Null(await BalanceAsync(_b.Id, _b.Warehouse, item));
        Assert.Equal(0, (await EpochAsync(epoch)).AppliedThroughSeq);
        var flagged = Assert.Single(await DiscrepanciesAsync(_a.Id));
        Assert.Equal(DiscrepancyKind.WarehouseNotHomedHere, flagged.Kind);
        Assert.Equal(_b.Warehouse, flagged.WarehouseId);
        Assert.Equal(item, flagged.ItemId);
        Assert.Empty(await DiscrepanciesAsync(_b.Id));
    }

    [Fact]
    public async Task Ingest_CloudOrOtherCompanyWarehouse_Refused()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();

        var cloud = await PostAsync(_a, epoch, Posted(1, Line(_cloudWarehouse, item, 4)));
        var foreignCompany = await PostAsync(_a, epoch, Posted(1, Line(_other.Warehouse, item, 4)));

        Assert.Equal("Refused", cloud.Outcome);
        Assert.Equal("Refused", foreignCompany.Outcome);
        Assert.Equal(0, await MoveCountAsync(_a.Id));
        Assert.Null(await BalanceAsync(_other.Id, _other.Warehouse, item));
        Assert.Equal(2, (await DiscrepanciesAsync(_a.Id)).Count(d => d.Kind == DiscrepancyKind.WarehouseNotHomedHere));
    }

    [Fact]
    public async Task Ingest_OtherHomesBatch_Forbidden_NothingApplied()
    {
        var epochB = await AnnounceAsync(_b);
        var item = Guid.NewGuid();

        var asOtherHome = await _a.Client.PostAsJsonAsync("/api/sync/events",
            new SyncEventsRequest(_b.Id, epochB, [Posted(1, Line(_b.Warehouse, item, 4))]), Web);
        var intoOtherEpoch = await _a.Client.PostAsJsonAsync("/api/sync/events",
            new SyncEventsRequest(_a.Id, epochB, [Posted(1, Line(_b.Warehouse, item, 4))]), Web);

        Assert.Equal(HttpStatusCode.Forbidden, asOtherHome.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, intoOtherEpoch.StatusCode);
        Assert.Equal(0, await MoveCountAsync(_b.Id));
        Assert.Equal(0, (await EpochAsync(epochB)).AppliedThroughSeq);
    }

    [Fact]
    public async Task Ingest_TransferMoveTwoLines_BothApplied()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        var move = Guid.CreateVersion7();
        await PostAsync(_a, epoch, Posted(1, Line(_a.Warehouse, item, 10)));

        await PostAsync(_a, epoch, Posted(2, Line(_a.Warehouse, item, -4, moveId: move), Line(_a.Warehouse2, item, 4, moveId: move)));

        Assert.Equal(6m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Equal(4m, await BalanceAsync(_a.Id, _a.Warehouse2, item));
        await using var db = Db();
        Assert.Equal(0m, await db.MirrorStockMoves.Where(m => m.MoveId == move).SumAsync(m => m.QuantityDelta));
        Assert.Equal(2, await db.MirrorStockMoves.CountAsync(m => m.MoveId == move));
    }

    [Fact]
    public async Task Ingest_MoveWithTwoLots_BothApplied()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        var move = Guid.CreateVersion7();

        await PostAsync(_a, epoch, Posted(1, Line(_a.Warehouse, item, 3, "L1", move), Line(_a.Warehouse, item, 2, "L2", move)));

        Assert.Equal(3m, await BalanceAsync(_a.Id, _a.Warehouse, item, "L1"));
        Assert.Equal(2m, await BalanceAsync(_a.Id, _a.Warehouse, item, "L2"));
        Assert.Equal(2, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_DuplicateLineInOneEvent_Summed()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        var move = Guid.CreateVersion7();

        await PostAsync(_a, epoch, Posted(1, Line(_a.Warehouse, item, 3, moveId: move), Line(_a.Warehouse, item, 2, moveId: move)));

        Assert.Equal(5m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Equal(1, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_LineAlreadyInMirror_BalanceUnchanged()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        var move = Guid.CreateVersion7();
        await PostAsync(_a, epoch, Posted(1, Line(_a.Warehouse, item, 5, moveId: move)));

        var response = await PostAsync(_a, epoch, Posted(2, Line(_a.Warehouse, item, 5, moveId: move), Line(_a.Warehouse, item, 1)));

        Assert.Equal(new SyncEventsResponse(2, "Applied", null, null), response);
        Assert.Equal(6m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        await using var db = Db();
        Assert.Equal(1, (await db.MirrorStockMoves.SingleAsync(m => m.MoveId == move)).Seq);
    }

    [Fact]
    public async Task Ingest_Rebase_SetsBalances_RecordsDifferences()
    {
        var first = await AnnounceAsync(_a);
        var same = Guid.NewGuid();
        var changed = Guid.NewGuid();
        var vanished = Guid.NewGuid();
        var appeared = Guid.NewGuid();
        await PostAsync(_a, first,
            Rebase(1, null),
            Posted(2, Line(_a.Warehouse, same, 5), Line(_a.Warehouse, changed, 8), Line(_a.Warehouse2, vanished, 3)));

        var second = await AnnounceAsync(_a, first);
        Assert.Null((await EpochAsync(first)).ClosedAt);
        var response = await PostAsync(_a, second, Rebase(1, first,
            new RebaseBalance(_a.Warehouse, same, "", 5), new RebaseBalance(_a.Warehouse, changed, "", 6), new RebaseBalance(_a.Warehouse, appeared, "L9", 2)));

        Assert.Equal(new SyncEventsResponse(1, "Applied", null, null), response);
        Assert.Equal(5m, await BalanceAsync(_a.Id, _a.Warehouse, same));
        Assert.Equal(6m, await BalanceAsync(_a.Id, _a.Warehouse, changed));
        Assert.Equal(0m, await BalanceAsync(_a.Id, _a.Warehouse2, vanished));
        Assert.Equal(2m, await BalanceAsync(_a.Id, _a.Warehouse, appeared, "L9"));

        var closed = await EpochAsync(first);
        Assert.NotNull(closed.ClosedAt);
        Assert.Equal(2, closed.AppliedThroughSeq);
        Assert.Equal("witness-ahead", closed.CloseReason);
        Assert.Null((await EpochAsync(second)).ClosedAt);
        await using (var db = Db())
        {
            Assert.Equal(second, (await db.SyncHomes.SingleAsync(h => h.Id == _a.Id)).CurrentEpochId);
        }

        var differences = (await DiscrepanciesAsync(_a.Id)).Where(d => d.Kind == DiscrepancyKind.RestoreRebase).OrderBy(d => d.HomeQuantity).ToList();
        Assert.Equal(3, differences.Count);
        Assert.Contains(differences, d => d.ItemId == changed && d.HomeQuantity == 6m && d.MirrorQuantity == 8m && d.EpochId == second);
        Assert.Contains(differences, d => d.ItemId == vanished && d.WarehouseId == _a.Warehouse2 && d.HomeQuantity == 0m && d.MirrorQuantity == 3m);
        Assert.Contains(differences, d => d.ItemId == appeared && d.LotNumber == "L9" && d.HomeQuantity == 2m && d.MirrorQuantity == 0m);

        var late = await PostAsync(_a, first, Posted(3, Line(_a.Warehouse, same, 1)));
        Assert.Equal(new SyncEventsResponse(2, "EpochClosed", null, null), late);
        Assert.Equal(5m, await BalanceAsync(_a.Id, _a.Warehouse, same));
    }

    [Fact]
    public async Task Ingest_FirstEpochRebase_NoDiscrepancies()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();

        var response = await PostAsync(_a, epoch, Rebase(1, null, new RebaseBalance(_a.Warehouse, item, "", 12)));

        Assert.Equal("Applied", response.Outcome);
        Assert.Equal(12m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Empty(await DiscrepanciesAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_RebaseLineInForeignWarehouse_Refused()
    {
        var epoch = await AnnounceAsync(_a);

        var response = await PostAsync(_a, epoch, Rebase(1, null, new RebaseBalance(_b.Warehouse, Guid.NewGuid(), "", 12)));

        Assert.Equal(new SyncEventsResponse(0, "Refused", null, "WarehouseNotHomedHere"), response);
        await using var db = Db();
        Assert.Equal(0, await db.MirrorStockBalances.CountAsync());
    }

    [Fact]
    public async Task Ingest_Rebase5000Balances_Applies()
    {
        var epoch = await AnnounceAsync(_a);
        var balances = Enumerable.Range(0, 5000)
            .Select(i => new RebaseBalance(i % 2 == 0 ? _a.Warehouse : _a.Warehouse2, Guid.NewGuid(), i % 3 == 0 ? $"LOT-{i:D6}" : "", 1000.5m + i))
            .ToArray();

        var response = await PostAsync(_a, epoch, Rebase(1, null, balances));

        Assert.Equal(new SyncEventsResponse(1, "Applied", null, null), response);
        await using var db = Db();
        Assert.Equal(5000, await db.MirrorStockBalances.CountAsync(b => b.HomeId == _a.Id));
        Assert.Equal(balances.Sum(b => b.Quantity), await db.MirrorStockBalances.Where(b => b.HomeId == _a.Id).SumAsync(b => b.Quantity));
    }

    [Fact]
    public async Task Ingest_CouponTwice_OneRow_StatusForwardOnly()
    {
        var epoch = await AnnounceAsync(_a);
        var register = Guid.NewGuid();

        var response = await PostAsync(_a, epoch,
            Event(1, SyncEventKind.CouponIssued, Coupon(register, 41)),
            Event(2, SyncEventKind.CouponIssued, Coupon(register, 41)),
            Event(3, SyncEventKind.CouponStatus, Status(register, 41, "Rejected")),
            Event(4, SyncEventKind.CouponStatus, Status(register, 41, "Accepted", 9001)),
            Event(5, SyncEventKind.CouponStatus, Status(register, 41, "Pending")),
            Event(6, SyncEventKind.CouponStatus, Status(register, 41, "Rejected")));

        Assert.Equal(new SyncEventsResponse(6, "Applied", null, null), response);
        await using var db = Db();
        var coupon = await db.MirrorFiscalCoupons.SingleAsync(c => c.RegisterId == register);
        Assert.Equal("Accepted", coupon.AtkStatus);
        Assert.Equal(9001UL, coupon.AtkTransactionNo);
        Assert.Equal(_a.Id, coupon.HomeId);
        Assert.Equal("sig-1", coupon.Signature);
        Assert.Empty(await DiscrepanciesAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_CouponStatusPendingAfterRejected_Ignored()
    {
        var epoch = await AnnounceAsync(_a);
        var register = Guid.NewGuid();

        await PostAsync(_a, epoch,
            Event(1, SyncEventKind.CouponIssued, Coupon(register, 41)),
            Event(2, SyncEventKind.CouponStatus, Status(register, 41, "Rejected")),
            Event(3, SyncEventKind.CouponStatus, Status(register, 41, "Pending")));

        await using var db = Db();
        Assert.Equal("Rejected", (await db.MirrorFiscalCoupons.SingleAsync(c => c.RegisterId == register)).AtkStatus);
    }

    [Fact]
    public async Task Ingest_CouponSignedFieldsDiffer_Flagged()
    {
        var epoch = await AnnounceAsync(_a);
        var register = Guid.NewGuid();

        var response = await PostAsync(_a, epoch,
            Event(1, SyncEventKind.CouponIssued, Coupon(register, 41)),
            Event(2, SyncEventKind.CouponIssued, Coupon(register, 41, "sig-2")));

        Assert.Equal(new SyncEventsResponse(2, "Applied", null, null), response);
        await using var db = Db();
        Assert.Equal("sig-1", (await db.MirrorFiscalCoupons.SingleAsync(c => c.RegisterId == register)).Signature);
        var flagged = Assert.Single(await DiscrepanciesAsync(_a.Id));
        Assert.Equal(DiscrepancyKind.CouponMismatch, flagged.Kind);
        Assert.Equal(epoch, flagged.EpochId);
    }

    [Fact]
    public async Task Ingest_CouponStatusForUnknownCoupon_IgnoredStillApplied()
    {
        var epoch = await AnnounceAsync(_a);
        var register = Guid.NewGuid();

        var response = await PostAsync(_a, epoch, Event(1, SyncEventKind.CouponStatus, Status(register, 41, "Accepted", 1)));

        Assert.Equal(new SyncEventsResponse(1, "Applied", null, null), response);
        await using var db = Db();
        Assert.Equal(0, await db.MirrorFiscalCoupons.CountAsync());
        Assert.Equal(1, await db.SyncReceivedEvents.CountAsync(e => e.EpochId == epoch));
    }

    [Fact]
    public async Task Ingest_CouponEventCarriedIntoNewEpoch_AdvancesWithoutDuplicate()
    {
        var first = await AnnounceAsync(_a);
        var register = Guid.NewGuid();
        var issued = Event(2, SyncEventKind.CouponIssued, Coupon(register, 41));
        await PostAsync(_a, first, Rebase(1, null), issued);

        var second = await AnnounceAsync(_a, first);
        var carried = issued with { Seq = 2 };
        SyncEventDto[] batch = [Rebase(1, first), carried, Event(3, SyncEventKind.CouponStatus, Status(register, 41, "Accepted", 5))];
        var response = await PostAsync(_a, second, batch);
        var again = await PostAsync(_a, second, batch);

        Assert.Equal(new SyncEventsResponse(3, "Applied", null, null), response);
        Assert.Equal(new SyncEventsResponse(3, "Applied", null, null), again);
        await using var db = Db();
        Assert.Equal("Accepted", (await db.MirrorFiscalCoupons.SingleAsync(c => c.RegisterId == register)).AtkStatus);
    }

    [Fact]
    public async Task Ingest_EmptyCheckpointApplied_TransferEventRecordedNotApplied_SequenceAdvances()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();

        var response = await PostAsync(_a, epoch,
            Raw(1, "Checkpoint", "{\"v\":1,\"rows\":[]}"),
            Raw(2, "TransferEvent", "{\"v\":1,\"half\":\"out\"}"),
            Posted(3, Line(_a.Warehouse, item, 2)));

        Assert.Equal(new SyncEventsResponse(3, "Applied", null, null), response);
        Assert.Equal(2m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        await using var db = Db();
        var received = await db.SyncReceivedEvents.Where(e => e.EpochId == epoch).OrderBy(e => e.Seq).ToListAsync();
        Assert.Equal([SyncEventKind.Checkpoint, SyncEventKind.TransferEvent, SyncEventKind.StockPosted], received.Select(e => e.Kind));
        Assert.NotNull(received[0].AppliedAt);
        Assert.Null(received[1].AppliedAt);
        Assert.NotNull(received[2].AppliedAt);
    }

    [Fact]
    public async Task Ingest_MalformedPayload_400_NothingApplied()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();

        var response = await SendAsync(_a, epoch, [Posted(1, Line(_a.Warehouse, item, 2)), Raw(2, "StockPosted", "{\"v\":1,\"lines\":\"x\"}")]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("SyncPayloadInvalid", await CodeOf(response));
        Assert.Equal(0, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_UnknownKind_400()
    {
        var epoch = await AnnounceAsync(_a);

        var named = await SendAsync(_a, epoch, [Raw(1, "StockMovement", "{\"v\":1}")]);
        var numeric = await SendAsync(_a, epoch, [Raw(1, "0", "{\"v\":1}")]);

        Assert.Equal(HttpStatusCode.BadRequest, named.StatusCode);
        Assert.Equal("SyncUnknownEventKind", await CodeOf(named));
        Assert.Equal("SyncUnknownEventKind", await CodeOf(numeric));
    }

    [Fact]
    public async Task Ingest_UnsupportedPayloadVersion_400_NothingApplied()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        var v2 = JsonSerializer.Serialize(new StockPostedPayload(2, "StockDocument", Guid.NewGuid(), null, Day, [Line(_a.Warehouse, item, 2)]), Web);

        var response = await SendAsync(_a, epoch, [Posted(1, Line(_a.Warehouse, item, 2)), Raw(2, "StockPosted", v2)]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("SyncPayloadVersionUnsupported", await CodeOf(response));
        Assert.Equal(0, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_BatchOverLimit_400()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        var events = Enumerable.Range(1, SyncIngest.MaxEvents + 1).Select(i => Posted(i, Line(_a.Warehouse, item, 1))).ToList();

        var response = await SendAsync(_a, epoch, events);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("SyncBatchTooLarge", await CodeOf(response));
        Assert.Equal(0, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_ConcurrentBatchesSameHome_Serialised()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        var batch = Enumerable.Range(1, 20).Select(i => Posted(i, Line(_a.Warehouse, item, 1))).ToArray();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SendAsync(_a, epoch, batch)));

        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(new SyncEventsResponse(20, "Applied", null, null), await response.Content.ReadFromJsonAsync<SyncEventsResponse>(Web));
        }
        Assert.Equal(20m, await BalanceAsync(_a.Id, _a.Warehouse, item));
        Assert.Equal(20, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Epochs_SameIdTwice_Idempotent()
    {
        var epoch = await AnnounceAsync(_a);

        var again = await _a.Client.PostAsJsonAsync("/api/sync/epochs", new OpenEpochRequest(epoch, null, "first"));

        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        await using var db = Db();
        var row = await db.SyncHomeEpochs.SingleAsync(e => e.HomeId == _a.Id);
        Assert.Equal(_a.CompanyId, row.CompanyId);
        Assert.Equal("first", row.Reason);
    }

    [Fact]
    public async Task Epochs_NewId_ClosesNothingByItself()
    {
        var first = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        await AnnounceAsync(_a, first);

        var response = await PostAsync(_a, first, Posted(1, Line(_a.Warehouse, item, 2)));

        Assert.Equal(new SyncEventsResponse(1, "Applied", null, null), response);
        Assert.Null((await EpochAsync(first)).ClosedAt);
    }

    [Fact]
    public async Task Epochs_ClosedId_409_SyncEpochClosed()
    {
        var first = await AnnounceAsync(_a);
        var second = await AnnounceAsync(_a, first);
        await PostAsync(_a, second, Rebase(1, first));

        var response = await _a.Client.PostAsJsonAsync("/api/sync/epochs", new OpenEpochRequest(first, null, "first"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("SyncEpochClosed", await CodeOf(response));
    }

    private async Task RehomeAsync(Guid warehouseId, Guid? homeId)
    {
        await using var db = Db();
        var row = await db.WarehouseHomes.SingleAsync(h => h.WarehouseId == warehouseId);
        db.WarehouseHomes.Remove(row);
        await db.SaveChangesAsync();
        if (homeId is { } home)
        {
            db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouseId, CompanyId = row.CompanyId, HomeId = home, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
    }

    private async Task<decimal> NetworkQuantityAsync(Guid warehouseId, Guid itemId)
    {
        await using var db = Db();
        return await db.MirrorStockBalances.Where(b => b.WarehouseId == warehouseId && b.ItemId == itemId).SumAsync(b => b.Quantity);
    }

    [Fact]
    public async Task Ingest_Rebase_WarehouseRehomedToOtherHome_ZeroedAndFlagged_NoDoubleCount()
    {
        var item = Guid.NewGuid();
        var firstA = await AnnounceAsync(_a);
        await PostAsync(_a, firstA, Rebase(1, null, new RebaseBalance(_a.Warehouse2, item, "", 5), new RebaseBalance(_a.Warehouse, item, "", 1)));
        await RehomeAsync(_a.Warehouse2, _b.Id);

        var secondA = await AnnounceAsync(_a, firstA);
        await PostAsync(_a, secondA, Rebase(1, firstA, new RebaseBalance(_a.Warehouse, item, "", 1)));

        Assert.Equal(0m, await BalanceAsync(_a.Id, _a.Warehouse2, item));
        var flagged = Assert.Single(await DiscrepanciesAsync(_a.Id));
        Assert.Equal(DiscrepancyKind.RestoreRebase, flagged.Kind);
        Assert.Equal(_a.Warehouse2, flagged.WarehouseId);
        Assert.Equal(0m, flagged.HomeQuantity);
        Assert.Equal(5m, flagged.MirrorQuantity);

        var firstB = await AnnounceAsync(_b);
        await PostAsync(_b, firstB, Rebase(1, null, new RebaseBalance(_a.Warehouse2, item, "", 7)));
        Assert.Equal(7m, await NetworkQuantityAsync(_a.Warehouse2, item));
    }

    [Fact]
    public async Task Ingest_Rebase_WarehouseReturnedToCloud_Zeroed()
    {
        var item = Guid.NewGuid();
        var first = await AnnounceAsync(_a);
        await PostAsync(_a, first, Rebase(1, null, new RebaseBalance(_a.Warehouse2, item, "L1", 4)));
        await RehomeAsync(_a.Warehouse2, null);

        var second = await AnnounceAsync(_a, first);
        await PostAsync(_a, second, Rebase(1, first));

        Assert.Equal(0m, await NetworkQuantityAsync(_a.Warehouse2, item));
        var flagged = Assert.Single(await DiscrepanciesAsync(_a.Id));
        Assert.Equal("L1", flagged.LotNumber);
        Assert.Equal(4m, flagged.MirrorQuantity);
    }

    [Fact]
    public async Task Ingest_RefusedRetriedTwice_OneDiscrepancy()
    {
        var epoch = await AnnounceAsync(_a);
        SyncEventDto[] batch = [Posted(1, Line(_b.Warehouse, Guid.NewGuid(), 1))];

        await PostAsync(_a, epoch, batch);
        var again = await PostAsync(_a, epoch, batch);

        Assert.Equal("Refused", again.Outcome);
        Assert.Single(await DiscrepanciesAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_SequenceConflictRetriedTwice_OneDiscrepancy()
    {
        var epoch = await AnnounceAsync(_a);
        var item = Guid.NewGuid();
        await PostAsync(_a, epoch, Posted(1, Line(_a.Warehouse, item, 4)));
        SyncEventDto[] batch = [Posted(1, Line(_a.Warehouse, item, 9))];

        await PostAsync(_a, epoch, batch);
        var again = await PostAsync(_a, epoch, batch);

        Assert.Equal("SequenceConflict", again.Outcome);
        Assert.Single(await DiscrepanciesAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_EventIdOfOtherHome_Refused_Flagged()
    {
        var epochB = await AnnounceAsync(_b);
        var shared = Posted(1, Line(_b.Warehouse, Guid.NewGuid(), 1));
        await PostAsync(_b, epochB, shared);
        var epochA = await AnnounceAsync(_a);
        SyncEventDto[] batch = [Event(1, SyncEventKind.StockPosted, new StockPostedPayload(1, "StockDocument", Guid.NewGuid(), null, Day, [Line(_a.Warehouse, Guid.NewGuid(), 1)]), shared.EventId)];

        var response = await PostAsync(_a, epochA, batch);
        await PostAsync(_a, epochA, batch);

        Assert.Equal(new SyncEventsResponse(0, "Refused", null, "EventIdInUse"), response);
        Assert.Equal(0, await MoveCountAsync(_a.Id));
        var flagged = Assert.Single(await DiscrepanciesAsync(_a.Id));
        Assert.Equal(DiscrepancyKind.SequenceConflict, flagged.Kind);
        Assert.Contains("EventIdInUse", flagged.Detail);
    }

    [Fact]
    public async Task Ingest_BodyOverLimit_413_NothingApplied()
    {
        var epoch = await AnnounceAsync(_a);
        var payload = JsonSerializer.SerializeToNode(new StockPostedPayload(1, "StockDocument", Guid.NewGuid(), null, Day, [Line(_a.Warehouse, Guid.NewGuid(), 1)]), Web)!;
        payload["pad"] = new string('x', (int)SyncIngest.MaxBodyBytes + 1024);
        var body = JsonSerializer.Serialize(new { homeId = _a.Id, epochId = epoch, events = new[] { new { eventId = Guid.CreateVersion7(), seq = 1, kind = "StockPosted", occurredAt = DateTimeOffset.UtcNow, payload } } }, Web);

        var response = await _a.Client.PostAsync("/api/sync/events", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, await MoveCountAsync(_a.Id));
    }

    [Fact]
    public async Task Ingest_CouponOnOtherCompanysRegister_Refused()
    {
        var register = Guid.NewGuid();
        await using (var db = Db())
        {
            var store = new Pako.Domain.Pos.Store { Id = Guid.NewGuid(), CompanyId = _other.CompanyId, Code = "S1", Name = "Other", WarehouseId = _other.Warehouse };
            db.PosStores.Add(store);
            db.PosRegisters.Add(new Pako.Domain.Pos.PosRegister { Id = register, CompanyId = _other.CompanyId, StoreId = store.Id, Code = "R1", Name = "Till" });
            await db.SaveChangesAsync();
        }
        var epoch = await AnnounceAsync(_a);

        var response = await PostAsync(_a, epoch, Event(1, SyncEventKind.CouponIssued, Coupon(register, 41)));

        Assert.Equal(new SyncEventsResponse(0, "Refused", null, "CouponRegisterForeign"), response);
        await using var check = Db();
        Assert.Equal(0, await check.MirrorFiscalCoupons.CountAsync());
        Assert.Equal(DiscrepancyKind.CouponMismatch, Assert.Single(await DiscrepanciesAsync(_a.Id)).Kind);
    }
}
