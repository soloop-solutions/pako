using Microsoft.EntityFrameworkCore;
using Pako.Domain.Inventory;

namespace Pako.Infrastructure.Sync;

public sealed class HomeGuardException : Exception
{
    public HomeGuardException() : base("WarehouseHomedElsewhere")
    {
    }
}

public static class HomeGuard
{
    public static void Check(PakoDbContext db, ISyncSide side)
    {
        if (Locations(db, side) is not { } locations) return;
        Refuse(Query(db, locations).ToList(), side);
    }

    public static async Task CheckAsync(PakoDbContext db, ISyncSide side, CancellationToken cancellationToken)
    {
        if (Locations(db, side) is not { } locations) return;
        Refuse(await Query(db, locations).ToListAsync(cancellationToken), side);
    }

    private static List<Guid>? Locations(PakoDbContext db, ISyncSide side)
    {
        if (side is OffSyncSide) return null;
        var locations = db.ChangeTracker.Entries<StockMove>()
            .Where(e => e.State == EntityState.Added && (side is not HomeSyncSide home || home.Covers(e.Entity.CompanyId)))
            .SelectMany(e => new[] { e.Entity.FromLocationId, e.Entity.ToLocationId })
            .Distinct()
            .ToList();
        return locations.Count == 0 ? null : locations;
    }

    private static IQueryable<Guid> Query(PakoDbContext db, List<Guid> locations) =>
        from location in db.StockLocations.AsNoTracking()
        join home in db.WarehouseHomes.AsNoTracking() on location.WarehouseId equals home.WarehouseId
        where locations.Contains(location.Id)
            && (location.Usage == LocationUsage.Internal || location.Usage == LocationUsage.Transit)
        select home.HomeId;

    private static void Refuse(List<Guid> homes, ISyncSide side)
    {
        var own = side is HomeSyncSide home ? home.HomeId : (Guid?)null;
        if (homes.Any(h => h != own)) throw new HomeGuardException();
    }
}
