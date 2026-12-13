using Microsoft.EntityFrameworkCore;
using Pako.Api.Sync;
using Pako.Domain.Inventory;
using Pako.Domain.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Services.Sync;

public sealed class SyncLinkService(PakoDbContext db, StockService stock, SyncOptions options, ILogger<SyncLinkService> logger)
{
    public const string RePaired = "re-paired";

    public async Task EnsureAsync()
    {
        if (!options.Paired) return;
        var homeId = options.HomeId!.Value;
        var pairedAt = options.PairedAt!.Value;
        var localCompanyId = options.LocalCompanyId!.Value;

        var link = await db.SyncLinks.SingleOrDefaultAsync();
        var newPairing = link is null || link.HomeId != homeId || link.PairedAt != pairedAt;
        if (link is null)
        {
            link = new SyncLink { HomeId = homeId, PairedAt = pairedAt };
            db.SyncLinks.Add(link);
        }
        else if (newPairing)
        {
            if (link.CloudCompanyId != options.CloudCompanyId!.Value || link.LocalCompanyId != localCompanyId)
            {
                link.MasterCursor = 0;
                link.HeldMasterItems = "[]";
                await ClearCompanyBoundStateAsync();
            }
            link.HomeId = homeId;
            link.PairedAt = pairedAt;
            link.NewEpochReason = RePaired;
            link.LastError = null;
            link.FailureCount = 0;
            link.NextAttemptAt = null;
        }
        link.CloudCompanyId = options.CloudCompanyId!.Value;
        link.LocalCompanyId = localCompanyId;
        link.CloudUrl = options.CloudUrl!.ToString();

        if (newPairing)
        {
            if (await db.Companies.AnyAsync(c => c.Id == localCompanyId))
            {
                var settings = await stock.SettingsAsync(localCompanyId);
                settings.NegativeStock = NegativeStockPolicy.Warn;
                settings.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                logger.LogWarning("The paired company {CompanyId} is not in this database: negative stock is not switched to Warn.", localCompanyId);
            }
        }
        await db.SaveChangesAsync();
    }

    private async Task ClearCompanyBoundStateAsync()
    {
        db.SyncIdMaps.RemoveRange(await db.SyncIdMaps.ToListAsync());
        db.WarehouseHomes.RemoveRange(await db.WarehouseHomes.ToListAsync());
        var now = DateTimeOffset.UtcNow;
        var unsent = await db.SyncOutbox.Where(r => r.AckedAt == null && r.SupersededAt == null).ToListAsync();
        foreach (var row in unsent) row.SupersededAt = now;
        if (unsent.Count > 0)
        {
            logger.LogWarning("Paired with another company: {Count} events of the previous pairing were never delivered and are dropped.", unsent.Count);
        }
    }
}
