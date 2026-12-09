namespace Pako.Infrastructure.Sync;

public interface ISyncSide
{
    static ISyncSide Cloud { get; } = new CloudSyncSide();
    static ISyncSide Off { get; } = new OffSyncSide();
    static ISyncSide Home(Guid homeId, Guid? localCompanyId = null) => new HomeSyncSide(homeId, localCompanyId);
}

public sealed record CloudSyncSide : ISyncSide;

public sealed record OffSyncSide : ISyncSide;

public sealed record HomeSyncSide(Guid HomeId, Guid? LocalCompanyId = null) : ISyncSide
{
    public bool Covers(Guid companyId) => LocalCompanyId is not { } local || local == companyId;
}
