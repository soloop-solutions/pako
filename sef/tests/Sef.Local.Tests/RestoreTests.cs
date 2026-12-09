using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sef.Contracts;
using Sef.Core.Sending;
using Sef.Core.Store;

namespace Sef.Local.Tests;

public class RestoreTests
{
    private static async Task<int> MarkRestored(string directory) =>
        await LocalCli.RunAsync(["mark-restored", "--data", directory], TextWriter.Null, TextWriter.Null);

    [Fact]
    public async Task Restored_IssueRefused_RegisterRestored_SendingContinues()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            Guid register;
            CouponResponse pending;
            await using (var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                register = await host.OnboardedRegisterAsync(1, 1);
                pending = await ClockGuardTests.Issued(host, register, "before-restore");
            }

            Assert.Equal(0, await MarkRestored(directory));

            await using var restored = await LocalHost.StartAsync(directory: directory, tenantId: tenant);
            var problem = await ClockGuardTests.Refused(await ClockGuardTests.Post(restored, register, "after-restore"), ProblemCodes.RegisterRestored);
            Assert.Contains("restored", problem.Message);

            restored.SetNow(restored.Now + SendPolicy.Grace + TimeSpan.FromSeconds(1));
            await restored.RunSendOnceAsync();

            var sent = await restored.WithStoreAsync(db => db.Coupons.AsNoTracking().SingleAsync(c => c.Id == pending.Id));
            Assert.Equal(Sef.Core.Store.CouponState.Accepted, sent.State);
            Assert.Equal(1, await restored.WithStoreAsync(db => db.Coupons.CountAsync()));
            Assert.Equal(1, restored.Atk.Calls);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Restored_RegisterCreatedAfterRestore_Issues()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            Guid frozen;
            await using (var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                frozen = await host.OnboardedRegisterAsync(1, 1);
                await ClockGuardTests.Issued(host, frozen, "before-restore");
            }

            Assert.Equal(0, await MarkRestored(directory));

            await using var restored = await LocalHost.StartAsync(directory: directory, tenantId: tenant);
            var fresh = await restored.OnboardedRegisterAsync(1, 2);

            await ClockGuardTests.Issued(restored, fresh, "new-till");
            await ClockGuardTests.Refused(await ClockGuardTests.Post(restored, frozen, "old-till"), ProblemCodes.RegisterRestored);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Restored_OnboardFrozenRegister_Refused_RegisterRestored_NoAtkCall()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            Guid frozen;
            await using (var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                frozen = await host.OnboardedRegisterAsync(1, 1);
            }

            Assert.Equal(0, await MarkRestored(directory));

            await using var restored = await LocalHost.StartAsync(directory: directory, tenantId: tenant);
            var response = await restored.Client.PostAsJsonAsync($"/v1/registers/{frozen}/onboard",
                new OnboardRegisterRequest("123456", "Biznesi Test", ReplaceUnreadableKey: true), JsonSerializerOptions.Web);

            var problem = await ClockGuardTests.Refused(response, ProblemCodes.RegisterRestored);
            Assert.Contains("new register", problem.Message);
            Assert.Equal(0, restored.Atk.Calls);
            Assert.Equal(0, await restored.WithStoreAsync(db => db.AuditEvents.CountAsync(e => e.Kind == AuditKinds.RegisterOnboarded)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
