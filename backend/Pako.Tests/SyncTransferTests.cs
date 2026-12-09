using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pako.Api.Contracts;
using Pako.Api.Services.Sync;
using Pako.Domain.Companies;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Tests;

public sealed class SyncTransferTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Home(Guid Id, Guid CompanyId, Guid Warehouse, Guid Warehouse2, HttpClient Client);

    private sealed class RecordingPoster : IInterHomeStockPoster
    {
        public List<string> Calls { get; } = new();

        public Task<Guid> PostOutAsync(Guid companyId, HomeTransfer t, CancellationToken ct)
        {
            Calls.Add($"out:{t.Id}");
            return Task.FromResult(Guid.NewGuid());
        }

        public Task<Guid> PostInAsync(Guid companyId, HomeTransfer t, IReadOnlyList<HomeTransferLine> received, CancellationToken ct)
        {
            Calls.Add($"in:{t.Id}:{received.Sum(l => l.Quantity)}");
            return Task.FromResult(Guid.NewGuid());
        }
    }

    private string _connectionString = null!;
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _owner = null!;
    private Guid _company;
    private Home _a = null!;
    private Home _b = null!;
    private Guid _cloudWarehouse;
    private Guid _cloudWarehouse2;
    private Guid _item;
    private Guid _item2;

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
            b.UseSetting("Platform:AllowSelfRegistration", "true");
            b.UseSetting("BackgroundJobs:Enabled", "false");
        });

        (_owner, _company) = await OwnerCompanyAsync();
        _a = await HomeAsync(_host, _company, "A");
        _b = await HomeAsync(_host, _company, "B");
        _cloudWarehouse = await WarehouseAsync(_company, "CLOUD", null);
        _cloudWarehouse2 = await WarehouseAsync(_company, "CLOUD2", null);
        _item = await ItemAsync(_company, 1001);
        _item2 = await ItemAsync(_company, 1002);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private PakoDbContext Db() => new(new DbContextOptionsBuilder<PakoDbContext>().UseNpgsql(_connectionString).Options);

    private async Task<(HttpClient Client, Guid CompanyId)> OwnerCompanyAsync()
    {
        var client = _host.CreateClient();
        var registered = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest($"owner-{Guid.NewGuid():N}@example.com", "Passw0rd!x"));
        registered.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await registered.Content.ReadFromJsonAsync<AuthResponse>())!.Token);
        var created = await client.PostAsJsonAsync("/api/companies", new CreateCompanyRequest("Transfer Co"));
        created.EnsureSuccessStatusCode();
        return (client, (await created.Content.ReadFromJsonAsync<CompanyResponse>(Web))!.Id);
    }

    private async Task<Guid> WarehouseAsync(Guid companyId, string code, Guid? homeId)
    {
        await using var db = Db();
        var warehouse = new Warehouse { Id = Guid.NewGuid(), CompanyId = companyId, Code = code, Name = code + " store" };
        db.Warehouses.Add(warehouse);
        await db.SaveChangesAsync();
        if (homeId is { } home)
        {
            db.WarehouseHomes.Add(new WarehouseHome { WarehouseId = warehouse.Id, CompanyId = companyId, HomeId = home, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        return warehouse.Id;
    }

    private async Task<Guid> ItemAsync(Guid companyId, int code)
    {
        await using var db = Db();
        var item = new Item { Id = Guid.NewGuid(), CompanyId = companyId, Code = code, Name = "Item " + code, Unit = "pc", TrackInventory = true };
        db.Items.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private async Task<Home> HomeAsync(WebApplicationFactory<Program> host, Guid companyId, string name)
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
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Home(homeId, companyId, await WarehouseAsync(companyId, name + "1", homeId), await WarehouseAsync(companyId, name + "2", homeId), client);
    }

    private static HttpClient As(WebApplicationFactory<Program> host, HttpClient template)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = template.DefaultRequestHeaders.Authorization;
        return client;
    }

    private string Base => $"/api/companies/{_company}/sync/transfers";

    private static CreateHomeTransferRequest Request(Guid source, Guid destination, params HomeTransferLineDto[] lines) =>
        new(source, destination, "Restock", lines);

    private async Task<HomeTransferResponse> CreateAsync(Guid source, Guid destination, params HomeTransferLineDto[] lines)
    {
        var response = await _owner.PostAsJsonAsync(Base, Request(source, destination, lines), Web);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<HomeTransferResponse>(Web))!;
    }

    private async Task<HomeTransferResponse> RowAsync(Guid id)
    {
        var list = (await _owner.GetFromJsonAsync<PaginatedResponse<HomeTransferResponse>>($"{Base}?pageSize=200", Web))!;
        return list.Items.Single(t => t.Id == id);
    }

    private static async Task<Guid> AnnounceAsync(Home home)
    {
        var epochId = Guid.CreateVersion7();
        var response = await home.Client.PostAsJsonAsync("/api/sync/epochs", new OpenEpochRequest(epochId, null, "first"));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return epochId;
    }

    private static SyncEventDto Half(long seq, Guid transferId, string half, params TransferEventLine[] lines) =>
        new(Guid.CreateVersion7(), seq, nameof(SyncEventKind.TransferEvent), DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new TransferEventPayload(1, transferId, half, lines), Web));

    private static async Task<SyncEventsResponse> PostAsync(Home home, Guid epochId, params SyncEventDto[] events)
    {
        var response = await home.Client.PostAsJsonAsync("/api/sync/events", new SyncEventsRequest(home.Id, epochId, events.ToList()), Web);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SyncEventsResponse>(Web))!;
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static async Task<List<HomeTransferDto>> InboxAsync(Home home) =>
        (await home.Client.GetFromJsonAsync<MasterDataResponse>("/api/sync/master", Web))!.Inbox.ToList();

    private async Task<List<SyncDiscrepancy>> TransferDiscrepanciesAsync(Guid transferId)
    {
        await using var db = Db();
        return await db.SyncDiscrepancies.Where(d => d.TransferId == transferId).ToListAsync();
    }

    private async Task<HomeTransferResponse> ShippedAsync(decimal quantity = 10m)
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, quantity));
        Assert.Equal(HttpStatusCode.OK, (await _a.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null)).StatusCode);
        var epoch = await AnnounceAsync(_a);
        Assert.Equal("Applied", (await PostAsync(_a, epoch, Half(1, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, quantity)))).Outcome);
        return transfer;
    }

    [Fact]
    public async Task Transfer_CloudRequest_ReachesSourceInbox()
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 5m));

        Assert.Equal("Requested", transfer.State);
        Assert.Equal(_a.Id, transfer.SourceHomeId);
        Assert.Equal(_b.Id, transfer.DestinationHomeId);
        Assert.Equal("A1 store", transfer.SourceWarehouseName);
        Assert.Equal(1, transfer.LineCount);
        Assert.NotNull(transfer.RequestedBy);

        var inbox = Assert.Single(await InboxAsync(_a));
        Assert.Equal(transfer.Id, inbox.Id);
        Assert.Equal("Requested", inbox.State);
        Assert.Equal(new HomeTransferLineDto(_item, null, 5m), Assert.Single(inbox.Lines));
        Assert.Empty(await InboxAsync(_b));
    }

    [Fact]
    public async Task Transfer_ApproveShipReceive_StatesAndInTransit()
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse,
            new HomeTransferLineDto(_item, null, 10m), new HomeTransferLineDto(_item2, "L1", 4m));

        var approve = await _a.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        Assert.Equal("Approved", (await approve.Content.ReadFromJsonAsync<HomeTransferDto>(Web))!.State);
        Assert.Equal("Approved", Assert.Single(await InboxAsync(_a)).State);
        Assert.Empty(await InboxAsync(_b));

        var epochA = await AnnounceAsync(_a);
        var shipped = await PostAsync(_a, epochA, Half(1, transfer.Id, TransferEventPayload.Out,
            new TransferEventLine(_item, null, 10m), new TransferEventLine(_item2, "L1", 4m)));
        Assert.Equal(new SyncEventsResponse(1, "Applied", null, null), shipped);

        var row = await RowAsync(transfer.Id);
        Assert.Equal("Shipped", row.State);
        Assert.Equal(14m, row.ShippedQuantity);
        Assert.Equal(0m, row.ReceivedQuantity);
        Assert.Equal(14m, row.ShippedQuantity - row.ReceivedQuantity);
        Assert.NotNull(row.ShippedAt);
        Assert.Empty(await InboxAsync(_a));
        Assert.Equal("Shipped", Assert.Single(await InboxAsync(_b)).State);

        var epochB = await AnnounceAsync(_b);
        var received = await PostAsync(_b, epochB, Half(1, transfer.Id, TransferEventPayload.In,
            new TransferEventLine(_item, null, 10m), new TransferEventLine(_item2, "L1", 4m)));
        Assert.Equal(new SyncEventsResponse(1, "Applied", null, null), received);

        row = await RowAsync(transfer.Id);
        Assert.Equal("Received", row.State);
        Assert.Equal(14m, row.ReceivedQuantity);
        Assert.Equal(0m, row.ShippedQuantity - row.ReceivedQuantity);
        Assert.NotNull(row.ReceivedAt);
        Assert.Empty(await InboxAsync(_b));
        Assert.Empty(await TransferDiscrepanciesAsync(transfer.Id));

        await using var db = Db();
        Assert.Equal(0, await db.MirrorStockMoves.CountAsync(m => m.CompanyId == _company));
        Assert.Equal(0, await db.MirrorStockBalances.CountAsync(m => m.CompanyId == _company));
        Assert.All(await db.SyncReceivedEvents.Where(e => e.CompanyId == _company).ToListAsync(), e => Assert.NotNull(e.AppliedAt));
    }

    [Fact]
    public async Task Transfer_OutHalfCarriedIntoNewEpoch_AppliedAfterRebase()
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));
        Assert.Equal(HttpStatusCode.OK, (await _a.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null)).StatusCode);
        var first = await AnnounceAsync(_a);
        var second = Guid.CreateVersion7();
        Assert.Equal(HttpStatusCode.NoContent,
            (await _a.Client.PostAsJsonAsync("/api/sync/epochs", new OpenEpochRequest(second, first, "restore"))).StatusCode);
        var rebase = new SyncEventDto(Guid.CreateVersion7(), 1, nameof(SyncEventKind.Rebase), DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToElement(new RebasePayload(1, first, "restore", []), Web));

        var applied = await PostAsync(_a, second, rebase, Half(2, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 10m)));

        Assert.Equal(("Applied", 2L), (applied.Outcome, applied.AppliedThrough));
        Assert.Equal("Shipped", (await RowAsync(transfer.Id)).State);
        Assert.Empty(await TransferDiscrepanciesAsync(transfer.Id));
    }

    [Fact]
    public async Task Transfer_ShipRoute_DoesNotChangeState()
    {
        var poster = new RecordingPoster();
        using var host = _host.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IInterHomeStockPoster>(poster)));
        var a = As(host, _a.Client);
        var b = As(host, _b.Client);
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null)).StatusCode);

        var ship = await a.PostAsync($"/api/sync/transfers/{transfer.Id}/ship", null);

        Assert.Equal(HttpStatusCode.OK, ship.StatusCode);
        Assert.Equal("Approved", (await ship.Content.ReadFromJsonAsync<HomeTransferDto>(Web))!.State);
        Assert.Equal([$"out:{transfer.Id}"], poster.Calls);
        var row = await RowAsync(transfer.Id);
        Assert.Equal("Approved", row.State);
        Assert.Equal(0m, row.ShippedQuantity);

        var early = await b.PostAsJsonAsync($"/api/sync/transfers/{transfer.Id}/receive",
            new ReceiveHomeTransferRequest([new HomeTransferLineDto(_item, null, 10m)]), Web);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal(HomeTransfers.StateInvalid, await CodeOf(early));

        var epoch = await AnnounceAsync(_a);
        await PostAsync(_a, epoch, Half(1, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 10m)));
        var receive = await b.PostAsJsonAsync($"/api/sync/transfers/{transfer.Id}/receive",
            new ReceiveHomeTransferRequest([new HomeTransferLineDto(_item, null, 9m)]), Web);
        Assert.Equal(HttpStatusCode.OK, receive.StatusCode);
        Assert.Equal("Shipped", (await receive.Content.ReadFromJsonAsync<HomeTransferDto>(Web))!.State);
        Assert.Equal($"in:{transfer.Id}:9", poster.Calls[^1]);
        row = await RowAsync(transfer.Id);
        Assert.Equal("Shipped", row.State);
        Assert.Equal(0m, row.ReceivedQuantity);
    }

    [Fact]
    public async Task Transfer_OutHalfFromNonSourceHome_Refused()
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));
        Assert.Equal(HttpStatusCode.OK, (await _a.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null)).StatusCode);
        var epochB = await AnnounceAsync(_b);

        var response = await PostAsync(_b, epochB, Half(1, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 10m)));

        Assert.Equal(new SyncEventsResponse(0, "Refused", null, HomeTransfers.HalfForeign), response);
        Assert.Equal("Approved", (await RowAsync(transfer.Id)).State);
        var flag = Assert.Single(await TransferDiscrepanciesAsync(transfer.Id));
        Assert.Equal(_b.Id, flag.HomeId);

        var epochA = await AnnounceAsync(_a);
        var inFromSource = await PostAsync(_a, epochA, Half(1, transfer.Id, TransferEventPayload.In, new TransferEventLine(_item, null, 10m)));
        Assert.Equal(new SyncEventsResponse(0, "Refused", null, HomeTransfers.HalfForeign), inFromSource);
    }

    [Fact]
    public async Task Transfer_ReceiveShort_TransferQuantityDiscrepancy()
    {
        var transfer = await ShippedAsync(10m);
        var epochB = await AnnounceAsync(_b);

        var response = await PostAsync(_b, epochB,
            Half(1, transfer.Id, TransferEventPayload.In, new TransferEventLine(_item, null, 7m)),
            Half(2, transfer.Id, TransferEventPayload.In, new TransferEventLine(_item, null, 7m)));

        Assert.Equal("Applied", response.Outcome);
        var row = await RowAsync(transfer.Id);
        Assert.Equal("Received", row.State);
        Assert.Equal(7m, row.ReceivedQuantity);
        Assert.Equal(3m, row.ShippedQuantity - row.ReceivedQuantity);

        var flag = Assert.Single(await TransferDiscrepanciesAsync(transfer.Id));
        Assert.Equal(DiscrepancyKind.TransferQuantity, flag.Kind);
        Assert.Equal(_b.Id, flag.HomeId);
        Assert.Equal(_item, flag.ItemId);
        Assert.Equal(_b.Warehouse, flag.WarehouseId);
        Assert.Equal(7m, flag.HomeQuantity);
        Assert.Equal(10m, flag.MirrorQuantity);

        var list = (await _owner.GetFromJsonAsync<PaginatedResponse<DiscrepancyResponse>>(
            $"/api/companies/{_company}/sync/discrepancies?kind=TransferQuantity", Web))!;
        Assert.Equal(transfer.Id, Assert.Single(list.Items).TransferId);
    }

    [Fact]
    public async Task Transfer_ReceiveOver_AndUnlistedItem_Discrepancies()
    {
        var transfer = await ShippedAsync(10m);
        var epochB = await AnnounceAsync(_b);

        await PostAsync(_b, epochB, Half(1, transfer.Id, TransferEventPayload.In,
            new TransferEventLine(_item, null, 6m), new TransferEventLine(_item, null, 6m), new TransferEventLine(_item2, null, 1m)));

        var row = await RowAsync(transfer.Id);
        Assert.Equal(13m, row.ReceivedQuantity);
        var flags = (await TransferDiscrepanciesAsync(transfer.Id)).OrderBy(f => f.MirrorQuantity).ToList();
        Assert.Equal(2, flags.Count);
        Assert.Equal((_item2, 1m, 0m), (flags[0].ItemId!.Value, flags[0].HomeQuantity!.Value, flags[0].MirrorQuantity!.Value));
        Assert.Equal((_item, 12m, 10m), (flags[1].ItemId!.Value, flags[1].HomeQuantity!.Value, flags[1].MirrorQuantity!.Value));
    }

    [Fact]
    public async Task Transfer_CancelAfterShip_Refused()
    {
        var transfer = await ShippedAsync();

        var cancel = await _owner.PostAsync($"{Base}/{transfer.Id}/cancel", null);

        Assert.Equal(HttpStatusCode.Conflict, cancel.StatusCode);
        Assert.Equal(HomeTransfers.StateInvalid, await CodeOf(cancel));
        Assert.Equal("Shipped", (await RowAsync(transfer.Id)).State);

        var requested = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 1m));
        var cancelled = await _owner.PostAsync($"{Base}/{requested.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        var body = (await cancelled.Content.ReadFromJsonAsync<HomeTransferResponse>(Web))!;
        Assert.Equal("Cancelled", body.State);
        Assert.NotNull(body.CancelledAt);
        Assert.Equal(HttpStatusCode.Conflict, (await _owner.PostAsync($"{Base}/{requested.Id}/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _a.Client.PostAsync($"/api/sync/transfers/{requested.Id}/approve", null)).StatusCode);

        var approved = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 1m));
        Assert.Equal(HttpStatusCode.OK, (await _owner.PostAsync($"{Base}/{approved.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _owner.PostAsync($"{Base}/{approved.Id}/cancel", null)).StatusCode);
        Assert.DoesNotContain(await InboxAsync(_a), t => t.Id == requested.Id || t.Id == approved.Id);
    }

    [Fact]
    public async Task Transfer_ShipByNonSourceHome_403()
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));

        var approveByDestination = await _b.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, approveByDestination.StatusCode);
        Assert.Equal(HomeTransfers.NotYourHome, await CodeOf(approveByDestination));
        Assert.Equal(HttpStatusCode.OK, (await _a.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null)).StatusCode);

        var ship = await _b.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/ship", null);
        Assert.Equal(HttpStatusCode.Forbidden, ship.StatusCode);
        Assert.Equal(HomeTransfers.NotYourHome, await CodeOf(ship));

        var receive = await _a.Client.PostAsJsonAsync($"/api/sync/transfers/{transfer.Id}/receive",
            new ReceiveHomeTransferRequest([new HomeTransferLineDto(_item, null, 10m)]), Web);
        Assert.Equal(HttpStatusCode.Forbidden, receive.StatusCode);
        Assert.Equal("Approved", (await RowAsync(transfer.Id)).State);
    }

    [Fact]
    public async Task Transfer_DefaultPoster_409_InterHomeTransferUnavailable()
    {
        using (var scope = _host.Services.CreateScope())
        {
            Assert.IsType<UnavailableInterHomeStockPoster>(scope.ServiceProvider.GetRequiredService<IInterHomeStockPoster>());
        }
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));
        Assert.Equal(HttpStatusCode.OK, (await _a.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null)).StatusCode);

        var ship = await _a.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/ship", null);

        Assert.Equal(HttpStatusCode.Conflict, ship.StatusCode);
        Assert.Equal("InterHomeTransferUnavailable", await CodeOf(ship));
        using (var doc = JsonDocument.Parse(await ship.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Transfers between shops need an update of the stock module that is not installed yet.",
                doc.RootElement.GetProperty("title").GetString());
        }
        var sq = new HttpRequestMessage(HttpMethod.Post, $"/api/sync/transfers/{transfer.Id}/ship");
        sq.Headers.AcceptLanguage.ParseAdd("sq");
        var shipSq = await _a.Client.SendAsync(sq);
        using (var doc = JsonDocument.Parse(await shipSq.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Transferimet ndërmjet dyqaneve kërkojnë një përditësim të modulit të stokut që nuk është instaluar ende.",
                doc.RootElement.GetProperty("title").GetString());
        }
        Assert.Equal("Approved", (await RowAsync(transfer.Id)).State);

        var epoch = await AnnounceAsync(_a);
        await PostAsync(_a, epoch, Half(1, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 10m)));
        var receive = await _b.Client.PostAsJsonAsync($"/api/sync/transfers/{transfer.Id}/receive",
            new ReceiveHomeTransferRequest([new HomeTransferLineDto(_item, null, 10m)]), Web);
        Assert.Equal(HttpStatusCode.Conflict, receive.StatusCode);
        Assert.Equal("InterHomeTransferUnavailable", await CodeOf(receive));
        Assert.Equal("Shipped", (await RowAsync(transfer.Id)).State);
    }

    [Fact]
    public void Transfer_PosterRegistration_OwnerImplementationWins()
    {
        var defaults = new ServiceCollection();
        HomeTransfers.Register(defaults);
        using (var provider = defaults.BuildServiceProvider())
        {
            Assert.IsType<UnavailableInterHomeStockPoster>(provider.CreateScope().ServiceProvider.GetRequiredService<IInterHomeStockPoster>());
        }

        var owned = new ServiceCollection();
        owned.AddScoped<IInterHomeStockPoster, RecordingPoster>();
        HomeTransfers.Register(owned);
        using var ownedProvider = owned.BuildServiceProvider();
        Assert.IsType<RecordingPoster>(ownedProvider.CreateScope().ServiceProvider.GetRequiredService<IInterHomeStockPoster>());
    }

    [Fact]
    public async Task Transfer_Create_Validates()
    {
        var line = new HomeTransferLineDto(_item, null, 1m);
        async Task<string?> Refused(CreateHomeTransferRequest request)
        {
            var response = await _owner.PostAsJsonAsync(Base, request, Web);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return await CodeOf(response);
        }

        Assert.Equal(HomeTransfers.WarehouseInvalid, await Refused(Request(_a.Warehouse, _a.Warehouse, line)));
        Assert.Equal(HomeTransfers.SameHome, await Refused(Request(_a.Warehouse, _a.Warehouse2, line)));
        Assert.Equal(HomeTransfers.SameHome, await Refused(Request(_cloudWarehouse, _cloudWarehouse2, line)));
        Assert.Equal(HomeTransfers.WarehouseInvalid, await Refused(Request(_a.Warehouse, Guid.NewGuid(), line)));
        Assert.Equal(HomeTransfers.ItemUnknown, await Refused(Request(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(Guid.NewGuid(), null, 1m))));
        Assert.Equal(HomeTransfers.LinesInvalid, await Refused(Request(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 0m))));
        Assert.Equal(HomeTransfers.LinesInvalid, await Refused(Request(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, -2m))));
        Assert.Equal(HomeTransfers.LinesInvalid, await Refused(Request(_a.Warehouse, _b.Warehouse)));
        Assert.Equal(HomeTransfers.LinesInvalid, await Refused(Request(_a.Warehouse, _b.Warehouse, line, line)));

        var (_, otherCompany) = await OwnerCompanyAsync();
        var foreignWarehouse = await WarehouseAsync(otherCompany, "FOREIGN", null);
        var foreignItem = await ItemAsync(otherCompany, 1001);
        Assert.Equal(HomeTransfers.WarehouseInvalid, await Refused(Request(_a.Warehouse, foreignWarehouse, line)));
        Assert.Equal(HomeTransfers.ItemUnknown, await Refused(Request(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(foreignItem, null, 1m))));

        var fromCloud = await CreateAsync(_cloudWarehouse, _b.Warehouse, line);
        Assert.Null(fromCloud.SourceHomeId);
        Assert.Equal(_b.Id, fromCloud.DestinationHomeId);
        await using var db = Db();
        Assert.Equal(1, await db.HomeTransfers.CountAsync(t => t.CompanyId == _company));
    }

    [Fact]
    public async Task Transfer_CompanyIsolation_404()
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));
        var (stranger, strangerCompany) = await OwnerCompanyAsync();
        var otherHome = await HomeAsync(_host, strangerCompany, "O");
        var strangerBase = $"/api/companies/{strangerCompany}/sync/transfers";

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"{strangerBase}/{transfer.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"{strangerBase}/{transfer.Id}/cancel", null)).StatusCode);
        Assert.Empty((await stranger.GetFromJsonAsync<PaginatedResponse<HomeTransferResponse>>(strangerBase, Web))!.Items);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(Base)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherHome.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherHome.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/ship", null)).StatusCode);
        Assert.Empty(await InboxAsync(otherHome));

        var epoch = await AnnounceAsync(otherHome);
        var response = await PostAsync(otherHome, epoch, Half(1, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 10m)));
        Assert.Equal(new SyncEventsResponse(0, "Refused", null, HomeTransfers.Unknown), response);
        Assert.Equal("Requested", (await RowAsync(transfer.Id)).State);
    }

    [Fact]
    public async Task Transfer_UnknownTransfer_Refused_AndMalformedHalf_400()
    {
        var epoch = await AnnounceAsync(_a);

        var response = await PostAsync(_a, epoch, Half(1, Guid.NewGuid(), TransferEventPayload.Out, new TransferEventLine(_item, null, 1m)));
        Assert.Equal(new SyncEventsResponse(0, "Refused", null, HomeTransfers.Unknown), response);

        var bad = new SyncEventDto(Guid.CreateVersion7(), 1, nameof(SyncEventKind.TransferEvent), DateTimeOffset.UtcNow,
            JsonDocument.Parse($"{{\"v\":1,\"transferId\":\"{Guid.NewGuid()}\",\"half\":\"sideways\",\"lines\":[]}}").RootElement.Clone());
        var malformed = await _a.Client.PostAsJsonAsync("/api/sync/events", new SyncEventsRequest(_a.Id, epoch, [bad]), Web);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(SyncIngest.PayloadInvalid, await CodeOf(malformed));

        var negative = Half(1, Guid.NewGuid(), TransferEventPayload.Out, new TransferEventLine(_item, null, -1m));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _a.Client.PostAsJsonAsync("/api/sync/events", new SyncEventsRequest(_a.Id, epoch, [negative]), Web)).StatusCode);
    }

    [Fact]
    public async Task Transfer_HalvesTwice_NoDoubleCount()
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));
        Assert.Equal(HttpStatusCode.OK, (await _a.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null)).StatusCode);
        var epochA = await AnnounceAsync(_a);
        var outHalf = Half(1, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 10m));

        Assert.Equal("Applied", (await PostAsync(_a, epochA, outHalf)).Outcome);
        Assert.Equal("Applied", (await PostAsync(_a, epochA, outHalf)).Outcome);
        Assert.Equal("Applied", (await PostAsync(_a, epochA, Half(2, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 10m)))).Outcome);
        Assert.Equal(10m, (await RowAsync(transfer.Id)).ShippedQuantity);

        var epochB = await AnnounceAsync(_b);
        await PostAsync(_b, epochB, Half(1, transfer.Id, TransferEventPayload.In, new TransferEventLine(_item, null, 10m)));
        await PostAsync(_b, epochB, Half(2, transfer.Id, TransferEventPayload.In, new TransferEventLine(_item, null, 10m)));
        var row = await RowAsync(transfer.Id);
        Assert.Equal(("Received", 10m, 10m), (row.State, row.ShippedQuantity, row.ReceivedQuantity));
    }

    [Fact]
    public async Task Transfer_InHalfBeforeShip_Refused_StateInvalid()
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));
        var epochB = await AnnounceAsync(_b);

        var response = await PostAsync(_b, epochB, Half(1, transfer.Id, TransferEventPayload.In, new TransferEventLine(_item, null, 10m)));

        Assert.Equal(new SyncEventsResponse(0, "Refused", null, HomeTransfers.HalfStateInvalid), response);
        Assert.Equal("Requested", (await RowAsync(transfer.Id)).State);
    }

    [Fact]
    public async Task Transfer_OutHalf_OnRequestedImpliesApproval_OnCancelledShipsWithDiscrepancy()
    {
        var requested = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));
        var cancelled = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 3m));
        Assert.Equal(HttpStatusCode.OK, (await _owner.PostAsync($"{Base}/{cancelled.Id}/cancel", null)).StatusCode);
        var epoch = await AnnounceAsync(_a);

        var response = await PostAsync(_a, epoch,
            Half(1, requested.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 8m), new TransferEventLine(_item2, null, 1m)),
            Half(2, cancelled.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 3m)));

        Assert.Equal("Applied", response.Outcome);
        var row = await RowAsync(requested.Id);
        Assert.Equal(("Shipped", 9m, 2), (row.State, row.ShippedQuantity, row.LineCount));
        Assert.NotNull(row.ApprovedAt);
        await using (var db = Db())
        {
            Assert.Equal(_a.Id, (await db.HomeTransfers.SingleAsync(t => t.Id == requested.Id)).ApprovedByHomeId);
        }
        var revived = await RowAsync(cancelled.Id);
        Assert.Equal(("Shipped", 3m), (revived.State, revived.ShippedQuantity));
        var flag = Assert.Single(await TransferDiscrepanciesAsync(cancelled.Id));
        Assert.Equal(DiscrepancyKind.TransferQuantity, flag.Kind);
        Assert.Equal(_a.Warehouse, flag.WarehouseId);
    }

    [Fact]
    public async Task Transfer_UserApprove_AndList_FiltersByStateAndHome()
    {
        var first = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 1m));
        var second = await CreateAsync(_b.Warehouse, _cloudWarehouse, new HomeTransferLineDto(_item, null, 2m));

        var approve = await _owner.PostAsync($"{Base}/{first.Id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var approved = (await approve.Content.ReadFromJsonAsync<HomeTransferResponse>(Web))!;
        Assert.Equal("Approved", approved.State);
        Assert.NotNull(approved.ApprovedAt);
        Assert.Equal(HttpStatusCode.Conflict, (await _owner.PostAsync($"{Base}/{first.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _a.Client.PostAsync($"/api/sync/transfers/{first.Id}/approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.PostAsync($"{Base}/{Guid.NewGuid()}/approve", null)).StatusCode);

        async Task<List<Guid>> Ids(string query) =>
            (await _owner.GetFromJsonAsync<PaginatedResponse<HomeTransferResponse>>($"{Base}?{query}", Web))!.Items.Select(t => t.Id).ToList();

        Assert.Equal([second.Id, first.Id], await Ids("page=1&pageSize=10"));
        Assert.Equal([first.Id], await Ids("state=Approved"));
        Assert.Equal([second.Id], await Ids("state=Requested"));
        Assert.Equal([first.Id], await Ids($"homeId={_a.Id}"));
        Assert.Equal([second.Id, first.Id], await Ids($"homeId={_b.Id}"));
        Assert.Equal([second.Id], await Ids("page=1&pageSize=1"));
        var paged = (await _owner.GetFromJsonAsync<PaginatedResponse<HomeTransferResponse>>($"{Base}?page=2&pageSize=1", Web))!;
        Assert.Equal((2, 2, 1, first.Id), (paged.Total, paged.Page, paged.PageSize, paged.Items.Single().Id));
        Assert.Equal(HttpStatusCode.BadRequest, (await _owner.GetAsync($"{Base}?state=Lost")).StatusCode);
    }

    [Fact]
    public async Task Transfer_IdTranslator_MapsItemIds()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var local = Guid.NewGuid();
        var cloud = Guid.NewGuid();
        var unmapped = Guid.NewGuid();
        db.SyncIdMaps.Add(new SyncIdMap { EntityType = IdTranslator.ItemEntity, LocalId = local, CloudId = cloud, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var transferId = Guid.NewGuid();
        SyncOutboxRow Row(Guid item) => new()
        {
            EventId = Guid.NewGuid(), Kind = SyncEventKind.TransferEvent, Seq = 1, CreatedAt = DateTimeOffset.UtcNow,
            Payload = JsonSerializer.Serialize(new TransferEventPayload(1, transferId, TransferEventPayload.Out, [new TransferEventLine(item, "L1", 2m)]), Web),
        };

        var translated = await new IdTranslator(db).TranslateAsync([Row(local)], default);

        Assert.Null(translated.Blocked);
        var payload = Assert.Single(translated.Events).Payload.Deserialize<TransferEventPayload>(Web)!;
        Assert.Equal(new TransferEventLine(cloud, "L1", 2m), Assert.Single(payload.Lines));
        Assert.Equal((1, transferId, "out"), (payload.V, payload.TransferId, payload.Half));
        Assert.StartsWith(IdTranslator.UnmappedItem, (await new IdTranslator(db).TranslateAsync([Row(unmapped)], default)).Blocked);
    }

    private static string MocksDirectory([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "apps", "web", "src", "mocks");

    [Fact]
    public async Task Transfer_ListResponse_MatchesFixtureShape()
    {
        await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 1m));

        using var real = JsonDocument.Parse(await _owner.GetStringAsync(Base));
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(MocksDirectory(), "sync-transfers.json")));

        Assert.Equal(fixture.RootElement.EnumerateObject().Select(p => p.Name), real.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(
            fixture.RootElement.GetProperty("items")[0].EnumerateObject().Select(p => p.Name),
            real.RootElement.GetProperty("items")[0].EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Transfer_Inbox_ShippedShowsShippedQuantities()
    {
        var transfer = await CreateAsync(_a.Warehouse, _b.Warehouse, new HomeTransferLineDto(_item, null, 10m));
        Assert.Equal(HttpStatusCode.OK, (await _a.Client.PostAsync($"/api/sync/transfers/{transfer.Id}/approve", null)).StatusCode);
        var epoch = await AnnounceAsync(_a);

        await PostAsync(_a, epoch, Half(1, transfer.Id, TransferEventPayload.Out,
            new TransferEventLine(_item, null, 8m), new TransferEventLine(_item2, null, 1m)));

        var inbox = Assert.Single(await InboxAsync(_b));
        Assert.Equal("Shipped", inbox.State);
        Assert.Equal(
            new[] { new HomeTransferLineDto(_item, null, 8m), new HomeTransferLineDto(_item2, null, 1m) }.OrderBy(l => l.ItemId),
            inbox.Lines.OrderBy(l => l.ItemId));
    }

    [Fact]
    public async Task Transfer_SecondDifferentOutHalf_DiscrepancyDeduped()
    {
        var transfer = await ShippedAsync(10m);
        var epoch = await AnnounceAsync(_a);

        Assert.Equal("Applied", (await PostAsync(_a, epoch, Half(1, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 7m)))).Outcome);
        Assert.Equal("Applied", (await PostAsync(_a, epoch, Half(2, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 7m)))).Outcome);
        Assert.Equal("Applied", (await PostAsync(_a, epoch, Half(3, transfer.Id, TransferEventPayload.Out, new TransferEventLine(_item, null, 10m)))).Outcome);

        var row = await RowAsync(transfer.Id);
        Assert.Equal(("Shipped", 10m), (row.State, row.ShippedQuantity));
        var flag = Assert.Single(await TransferDiscrepanciesAsync(transfer.Id));
        Assert.Equal(DiscrepancyKind.TransferQuantity, flag.Kind);
        Assert.Equal(_a.Id, flag.HomeId);
        Assert.Equal(_a.Warehouse, flag.WarehouseId);
    }

    [Fact]
    public async Task Transfer_EmptyHalf_400_ZeroReceiveAllowed()
    {
        var transfer = await ShippedAsync(10m);
        var epochB = await AnnounceAsync(_b);

        var empty = Half(1, transfer.Id, TransferEventPayload.In);
        var refused = await _b.Client.PostAsJsonAsync("/api/sync/events", new SyncEventsRequest(_b.Id, epochB, [empty]), Web);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(SyncIngest.PayloadInvalid, await CodeOf(refused));

        Assert.Equal("Applied", (await PostAsync(_b, epochB, Half(1, transfer.Id, TransferEventPayload.In, new TransferEventLine(_item, null, 0m)))).Outcome);
        var row = await RowAsync(transfer.Id);
        Assert.Equal(("Received", 0m), (row.State, row.ReceivedQuantity));
        Assert.Equal(0m, Assert.Single(await TransferDiscrepanciesAsync(transfer.Id)).HomeQuantity);
    }
}
