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
    public async Task Stub_PostSyncEvents_ReturnsFixture()
    {
        var request = FixtureValue<SyncEventsRequest>("sync-events-request.json");
        var result = await new SyncController().EventsStub(request);
        Assert.Equal(Fixture<SyncEventsResponse>("sync-events-response.json"), Json(Ok(result)));
    }

    [Fact]
    public async Task Stub_GetSyncMaster_ReturnsFixture()
    {
        var result = await new SyncController().MasterStub(0);
        Assert.Equal(Fixture<MasterDataResponse>("sync-master-response.json"), Json(Ok(result)));
    }

    [Fact]
    public async Task Stub_PostSyncPair_ReturnsPairing()
    {
        var result = await new SyncController().PairStub(new PairHomeRequest("ABCD-EFGH", "Prizren"));
        var body = Ok(result);
        Assert.NotEqual(Guid.Empty, body.HomeId);
        Assert.NotEqual(Guid.Empty, body.CloudCompanyId);
        Assert.False(string.IsNullOrEmpty(body.Token));
    }

    [Fact]
    public async Task Stub_PostSyncEpochs_Returns204()
    {
        var result = await new SyncController().OpenEpochStub(new OpenEpochRequest(Guid.NewGuid(), null, "Install"));
        Assert.IsType<NoContentResult>(result);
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
    public async Task Stub_PostCreateHome_ReturnsHomeStatusFixture()
    {
        var result = await new SyncAdminController().CreateHomeStub(CompanyId, new CreateHomeRequest("Prizren"));
        Assert.Equal(Fixture<HomeResponse>("sync-home-status.json"), Json(Ok(result)));
    }

    [Fact]
    public async Task Stub_PutHomeSettings_ReturnsHomeStatusFixture()
    {
        var result = await new SyncAdminController().HomeSettingsStub(CompanyId, Guid.NewGuid(), new HomeSettingsRequest(48));
        Assert.Equal(Fixture<HomeResponse>("sync-home-status.json"), Json(Ok(result)));
    }

    [Fact]
    public async Task Stub_PostPairingCode_ReturnsCode()
    {
        var body = Ok(await new SyncAdminController().PairingCodeStub(CompanyId, Guid.NewGuid()));
        Assert.False(string.IsNullOrEmpty(body.Code));
    }

    [Fact]
    public async Task Stub_PostRevokeHome_Returns204()
    {
        Assert.IsType<NoContentResult>(await new SyncAdminController().RevokeHomeStub(CompanyId, Guid.NewGuid()));
    }

    [Fact]
    public async Task Stub_PutWarehouseHome_Returns204()
    {
        var result = await new SyncAdminController().WarehouseHomeStub(CompanyId, Guid.NewGuid(), new WarehouseHomeRequest(null));
        Assert.IsType<NoContentResult>(result);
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
    public async Task Stub_GetDesktopSyncStatus_ReturnsFixture()
    {
        var result = await new DesktopSyncController().StatusStub();
        Assert.Equal(Fixture<DesktopSyncStatusResponse>("sync-desktop-status.json"), Json(Ok(result)));
    }

    [Fact]
    public void Stub_DesktopSyncActions_Return204()
    {
        var controller = new DesktopSyncController();
        Assert.IsType<NoContentResult>(controller.AfterRestoreStub());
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
