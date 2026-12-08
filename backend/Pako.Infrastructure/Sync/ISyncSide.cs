namespace Pako.Infrastructure.Sync;

public interface ISyncSide
{
    static ISyncSide Cloud { get; } = new CloudSyncSide();
    static ISyncSide Off { get; } = new OffSyncSide();
    static ISyncSide Home(Guid homeId) => new HomeSyncSide(homeId);
}

public sealed record CloudSyncSide : ISyncSide;

public sealed record OffSyncSide : ISyncSide;

public sealed record HomeSyncSide(Guid HomeId) : ISyncSide;
