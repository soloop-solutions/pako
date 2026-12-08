using Microsoft.Extensions.DependencyInjection;
using Sef.Core.Store;

namespace Sef.Tests;

internal sealed class CloudHost : ISefHost
{
    private readonly SefApi _api;
    private readonly MutableClock _clock;

    private CloudHost(SefApi api, MutableClock clock, FakeAtk atk)
    {
        _api = api;
        _clock = clock;
        Atk = atk;
        TenantId = Guid.NewGuid();
        Client = api.ClientFor(TenantId);
    }

    public Guid TenantId { get; }

    public HttpClient Client { get; }

    public FakeAtk Atk { get; }

    public DateTimeOffset Now => _clock.Now;

    public string CouponsTable => "sef.coupons";

    public string AuditEventsTable => "sef.audit_events";

    public static async Task<CloudHost> StartAsync()
    {
        var clock = MutableClock.StartingNow();
        var atk = new FakeAtk();
        return new CloudHost(await SefApi.CreateAsync(clock, atk), clock, atk);
    }

    public void SetNow(DateTimeOffset now) => _clock.Now = now;

    public async Task<Guid> OnboardedRegisterAsync(int branch, int pos) => (await _api.AddRegisterAsync(TenantId, branch: branch, pos: pos)).Id;

    public Task RunSendOnceAsync() => _api.NewJob().RunOnceAsync(CancellationToken.None);

    public async Task<T> WithStoreAsync<T>(Func<SefStoreContext, Task<T>> work)
    {
        using var scope = _api.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<SefStoreContext>());
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _api.DisposeAsync();
    }
}
