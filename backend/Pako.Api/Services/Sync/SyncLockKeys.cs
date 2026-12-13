namespace Pako.Api.Services.Sync;

public static class SyncLockKeys
{
    public static string Home(Guid homeId) => $"sync-home:{homeId}";

    public static string Ingest(Guid homeId) => $"sync-ingest:{homeId}";

    public static string Upload(Guid homeId) => $"sync-upload:{homeId}";

    public static string Heartbeat(Guid homeId) => $"sync-heartbeat:{homeId}";

    public static string Master(Guid homeId) => $"sync-master:{homeId}";

    public static string Pilot(Guid companyId) => $"sync-pilot:{companyId}";
}
