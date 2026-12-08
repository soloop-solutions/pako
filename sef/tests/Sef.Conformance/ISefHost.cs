using Sef.Core.Store;

namespace Sef.Conformance;

public interface ISefHost : IAsyncDisposable
{
    Guid TenantId { get; }

    HttpClient Client { get; }

    FakeAtk Atk { get; }

    DateTimeOffset Now { get; }

    string CouponsTable { get; }

    string AuditEventsTable { get; }

    void SetNow(DateTimeOffset now);

    Task<Guid> OnboardedRegisterAsync(int branch, int pos);

    Task RunSendOnceAsync();

    Task<T> WithStoreAsync<T>(Func<SefStoreContext, Task<T>> work);
}
