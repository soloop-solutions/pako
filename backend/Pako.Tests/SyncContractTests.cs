using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Contracts;
using Pako.Api.Controllers;
using Pako.Api.Services;
using Pako.Api.Services.Sync;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Tests;

public sealed class SyncContractTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly Guid CompanyId = Guid.Parse("c0a10000-0000-4000-8000-000000000001");

    private static string MocksDirectory([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "apps", "web", "src", "mocks");

    private static string Fixture<T>(string name)
    {
        var json = File.ReadAllText(Path.Combine(MocksDirectory(), name));
        return JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(json, Web), Web);
    }

    private static T FixtureValue<T>(string name) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(MocksDirectory(), name)), Web)!;

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, Web);

    private static T Ok<T>(ActionResult<T> result) => (T)((ObjectResult)result.Result!).Value!;

    [Fact]
    public void Fixture_SyncEventsRequest_ParsesAsValidBatch_ResponseFixtureMatchesRecord()
    {
        var request = FixtureValue<SyncEventsRequest>("sync-events-request.json");
        var parsed = SyncIngest.Parse(request);
        Assert.Equal(request.Events.Select(e => e.Seq), parsed.Select(e => e.Seq));
        Assert.All(parsed, e => Assert.IsType<StockPostedPayload>(e.Payload));
        var response = FixtureValue<SyncEventsResponse>("sync-events-response.json");
        Assert.Equal(new SyncEventsResponse(2, SyncIngest.Applied, null, null), response);
    }

    [Fact]
    public void Fixture_SyncEventsRequest_KindsAreSyncEventKindNames_PayloadsMatchCapture()
    {
        var request = FixtureValue<SyncEventsRequest>("sync-events-request.json");
        Assert.NotEmpty(request.Events);
        foreach (var e in request.Events)
        {
            Assert.True(Enum.TryParse<SyncEventKind>(e.Kind, out var kind), e.Kind);
            Assert.Equal(SyncEventKind.StockPosted, kind);
            var payload = e.Payload.Deserialize<StockPostedPayload>(Web)!;
            Assert.Equal(1, payload.V);
            Assert.NotEmpty(payload.Lines);
            Assert.Equal(JsonSerializer.Serialize(e.Payload), Json(payload));
        }
    }

    [Fact]
    public void Fixture_SyncMaster_MatchesRecord()
    {
        var json = File.ReadAllText(Path.Combine(MocksDirectory(), "sync-master-response.json"));
        var response = FixtureValue<MasterDataResponse>("sync-master-response.json");
        Assert.Equal(42, response.Cursor);
        Assert.False(response.HasMore);
        Assert.Equal("Kafe Lavazza 250g", Assert.Single(response.Items).Name);
        Assert.Single(Assert.Single(response.PriceLists).Lines);
        Assert.Equal("VAT18", Assert.Single(response.Taxes).Code);
        Assert.NotNull(Assert.Single(response.Warehouses).HomeId);
        using var raw = JsonDocument.Parse(json);
        using var shaped = JsonDocument.Parse(Json(response));
        Assert.Equal(raw.RootElement.EnumerateObject().Select(p => p.Name), shaped.RootElement.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Stub_PostSyncHeartbeat_Returns204()
    {
        var result = await new SyncController().HeartbeatStub(
            new HeartbeatRequest(DateTimeOffset.UtcNow, 0, null, new SefOutboxBands(0, 0, 0, 0, 0), "1.0.0", 0, null));
        Assert.IsType<NoContentResult>(result);
    }

    [Fact]
    public async Task Stub_TransferApproveShipReceive_Home_ReturnTransfer()
    {
        var controller = new SyncController();
        var id = Guid.NewGuid();
        Assert.Equal("Approved", Ok(await controller.ApproveStub(id)).State);
        Assert.Equal("Shipped", Ok(await controller.ShipStub(id)).State);
        var received = Ok(await controller.ReceiveStub(id, new ReceiveHomeTransferRequest(new List<HomeTransferLineDto>())));
        Assert.Equal("Received", received.State);
        Assert.Equal(id, received.Id);
    }

    [Fact]
    public async Task Stub_GetSyncHomes_ReturnsFixture()
    {
        var result = await new SyncAdminController().HomesStub(CompanyId);
        Assert.Equal(Fixture<PaginatedResponse<HomeResponse>>("sync-homes.json"), Json(Ok(result)));
    }

    [Fact]
    public async Task Stub_PutHomeSettings_ReturnsHomeStatusFixture()
    {
        var result = await new SyncAdminController().HomeSettingsStub(CompanyId, Guid.NewGuid(), new HomeSettingsRequest(48));
        Assert.Equal(Fixture<HomeResponse>("sync-home-status.json"), Json(Ok(result)));
    }

    [Fact]
    public async Task Stub_GetDiscrepancies_ReturnsFixture()
    {
        var result = await new SyncAdminController().DiscrepanciesStub(CompanyId);
        Assert.Equal(Fixture<PaginatedResponse<DiscrepancyResponse>>("sync-discrepancies.json"), Json(Ok(result)));
    }

    [Fact]
    public async Task Stub_PostAcknowledgeDiscrepancy_ReturnsAcknowledgedRow()
    {
        var first = FixtureValue<PaginatedResponse<DiscrepancyResponse>>("sync-discrepancies.json").Items[0];
        var body = Ok(await new SyncAdminController().AcknowledgeStub(CompanyId, first.Id, new AcknowledgeRequest("seen")));
        Assert.NotNull(body.AcknowledgedAt);
        Assert.Equal("seen", body.Note);
    }

    [Fact]
    public async Task Stub_GetNetworkStock_ReturnsFixture()
    {
        var result = await new SyncAdminController().NetworkStockStub(CompanyId);
        Assert.Equal(Fixture<PaginatedResponse<NetworkStockRow>>("sync-network-stock.json"), Json(Ok(result)));
    }

    [Fact]
    public async Task Stub_GetNetworkStockExport_AnswersXlsx()
    {
        var result = await new SyncAdminController().NetworkStockExportStub(CompanyId);
        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal(ExcelExportService.XlsxContentType, file.ContentType);
        Assert.NotEmpty(file.FileContents);
    }

    [Fact]
    public async Task Stub_GetSyncTransfers_ReturnsFixture()
    {
        var result = await new SyncAdminController().TransfersStub(CompanyId);
        Assert.Equal(Fixture<PaginatedResponse<HomeTransferResponse>>("sync-transfers.json"), Json(Ok(result)));
    }

    [Fact]
    public async Task Stub_PostCreateTransfer_ReturnsFirstFixtureRow()
    {
        var first = FixtureValue<PaginatedResponse<HomeTransferResponse>>("sync-transfers.json").Items[0];
        var request = new CreateHomeTransferRequest(first.SourceWarehouseId, first.DestinationWarehouseId, first.Note, new List<HomeTransferLineDto>());
        var body = Ok(await new SyncAdminController().CreateTransferStub(CompanyId, request));
        Assert.Equal(Json(first), Json(body));
    }

    [Fact]
    public async Task Stub_PostApproveAndCancelTransfer_ReturnTransfer()
    {
        var controller = new SyncAdminController();
        var first = FixtureValue<PaginatedResponse<HomeTransferResponse>>("sync-transfers.json").Items[0];
        Assert.Equal("Approved", Ok(await controller.ApproveTransferStub(CompanyId, first.Id)).State);
        Assert.Equal("Cancelled", Ok(await controller.CancelTransferStub(CompanyId, first.Id)).State);
    }

    [Fact]
    public void Stub_DesktopSyncActions_Return204()
    {
        var controller = new DesktopSyncController();
        Assert.IsType<NoContentResult>(controller.CheckpointStub());
        Assert.IsType<NoContentResult>(controller.RebaseStub());
    }

    private static WebApplicationFactory<Program> Host(string connection, bool desktop) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("ConnectionStrings:Default", connection);
            b.UseSetting("Jwt:Key", new string('k', 48));
            b.UseSetting("PAKO_FISCAL_KEY", Convert.ToBase64String(new byte[32]));
            b.UseSetting("ATK_APPLICATION_ID", "1");
            b.UseSetting("ATK_BASE_URL", "https://fiskalizimi.atk-ks.org");
            b.UseSetting("Desktop:Enabled", desktop ? "true" : "false");
            b.UseSetting("Desktop:LaunchSecret", "s3cret");
        });

    [Fact]
    public async Task DesktopSync_HiddenWhenDesktopDisabled()
    {
        await using var db = await PostgresTestDatabase.CreateAsync();
        var connection = db.Database.GetConnectionString()!;
        using var hosted = Host(connection, false);
        using var client = hosted.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", "pako_launch=s3cret");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/desktop/sync/status")).StatusCode);
        foreach (var path in new[] { "after-restore", "checkpoint", "rebase" })
        {
            var response = await client.PostAsync($"/api/desktop/sync/{path}", null);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }
}
