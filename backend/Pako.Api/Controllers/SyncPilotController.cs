using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pako.Api.Authorization;
using Pako.Api.Contracts;
using Pako.Domain.Inventory;

namespace Pako.Api.Controllers;

[ApiController]
[Route("api/companies/{companyId:guid}/sync/pilot")]
[Authorize]
public class SyncPilotController : ControllerBase
{
    private static readonly Guid Warehouse = Guid.Parse("7a110000-0000-4000-8000-000000000001");
    private static readonly Guid Laptop = Guid.Parse("1e770000-0000-4000-8000-000000000001");
    private static readonly Guid Vitamin = Guid.Parse("1e770000-0000-4000-8000-000000000002");

    [HttpPost("plan", Name = "SyncPilotPlan")]
    [RequireCompanyAccess(adminOnly: true)]
    public ActionResult<PilotPlanResponse> Plan(Guid companyId, PilotPlanRequest request) =>
        Ok(new PilotPlanResponse(
            [new PilotWarehouseLine(Warehouse, "PRZ", "Prizren shop", null, "Blocked", 42m, 2730.5m, 0, 0)],
            [
                new PilotStockLeftLine(Warehouse, Laptop, 1001, "Laptop", null, 12m, 2400m),
                new PilotStockLeftLine(Warehouse, Vitamin, 1002, "Vitamin C", "L-2026-11", 30m, 330.5m),
            ],
            [new PilotUnmappedItem(Vitamin, 1002, "Vitamin C", "NotInMasterFeed")],
            [new PilotRegisterCoupons(Guid.Parse("4e610000-0000-4000-8000-000000000001"), "K1", "Arka 1", Warehouse, 1840, 2, 0, 1840)],
            [
                new SaveStockDocumentRequest(StockDocumentType.Opening, new DateOnly(2026, 12, 9), Warehouse,
                [
                    new StockDocumentLineRequest(Laptop, 12m, 200m),
                    new StockDocumentLineRequest(Vitamin, 30m, 11.0167m, LotNumber: "L-2026-11", ExpiryDate: new DateOnly(2027, 6, 30)),
                ], Notes: "Pilot migration"),
            ],
            ["PilotWarehouseHasCloudStock:PRZ"]));

    [HttpPost("apply", Name = "SyncPilotApply")]
    [RequireCompanyAccess(adminOnly: true)]
    public ActionResult<PilotApplyResponse> Apply(Guid companyId, PilotPlanRequest request) =>
        Ok(new PilotApplyResponse([Warehouse], []));

    [HttpPost("rollback", Name = "SyncPilotRollback")]
    [RequireCompanyAccess(adminOnly: true)]
    public ActionResult<PilotRollbackResponse> Rollback(Guid companyId, PilotRollbackRequest request) =>
        Ok(new PilotRollbackResponse([Warehouse], []));
}
