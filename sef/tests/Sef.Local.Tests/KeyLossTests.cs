using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sef.Core.Keys;
using Sef.Core.Sending;

namespace Sef.Local.Tests;

public class KeyLossTests
{
    [Fact]
    public async Task IssuedCoupon_StillSent_AfterSigningKeyBecomesUnreadable()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var issued = await ClockGuardTests.Issued(host, register, "before-key-loss");

        var foreign = host.Services.GetRequiredService<IKeyStore>().Protect("not this register's key", Guid.NewGuid());
        await host.WithStoreAsync(db => db.Registers.Where(r => r.Id == register).ExecuteUpdateAsync(u => u.SetProperty(r => r.EncryptedPrivateKeyPem, foreign)));
        var refused = await ClockGuardTests.Post(host, register, "after-key-loss");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);

        host.SetNow(host.Now + SendPolicy.Grace + TimeSpan.FromSeconds(1));
        await host.RunSendOnceAsync();

        var sent = await host.WithStoreAsync(db => db.Coupons.AsNoTracking().SingleAsync(c => c.Id == issued.Id));
        Assert.Equal(Sef.Core.Store.CouponState.Accepted, sent.State);
        Assert.Equal([sent.PosCouponDetails], host.Atk.SentDetails);
    }
}
