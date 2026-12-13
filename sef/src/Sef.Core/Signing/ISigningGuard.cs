using Sef.Core.Store;

namespace Sef.Core.Signing;

public interface ISigningGuard
{
    Task EnsureCanSignAsync(SefStoreContext db, SefRegister register, DateTimeOffset now, CancellationToken ct);

    Task EnsureCanOnboardAsync(SefStoreContext db, SefRegister register, CancellationToken ct);

    void Signed(Guid tenantId, DateTimeOffset issuedAt);
}

public sealed class NoSigningGuard : ISigningGuard
{
    public Task EnsureCanSignAsync(SefStoreContext db, SefRegister register, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;

    public Task EnsureCanOnboardAsync(SefStoreContext db, SefRegister register, CancellationToken ct) => Task.CompletedTask;

    public void Signed(Guid tenantId, DateTimeOffset issuedAt)
    {
    }
}
