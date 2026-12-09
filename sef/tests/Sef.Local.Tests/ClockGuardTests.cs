using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sef.Contracts;
using Sef.Core.Sending;
using Sef.Core.Signing;
using Sef.Core.Store;

namespace Sef.Local.Tests;

public class ClockGuardTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    internal static IssueCouponRequest Sale(Guid registerId, DateTimeOffset time, string key, CouponKind kind = CouponKind.Sale) => new(
        key, registerId, kind, time, "operator-1",
        [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);

    internal static Task<HttpResponseMessage> Post(LocalHost host, Guid registerId, string key, CouponKind kind = CouponKind.Sale, DateTimeOffset? time = null) =>
        host.Client.PostAsJsonAsync("/v1/coupons", Sale(registerId, time ?? host.Now, key, kind), Json);

    internal static async Task<CouponResponse> Issued(LocalHost host, Guid registerId, string key, CouponKind kind = CouponKind.Sale, DateTimeOffset? time = null)
    {
        var response = await Post(host, registerId, key, kind, time);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CouponResponse>(Json))!;
    }

    internal static async Task<ProblemResponse> Refused(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = (await response.Content.ReadFromJsonAsync<ProblemResponse>(Json))!;
        Assert.Equal(code, problem.Code);
        return problem;
    }

    private static Task<int> CouponCount(LocalHost host) => host.WithStoreAsync(db => db.Coupons.CountAsync());

    private static Task<List<SefAuditEvent>> ClockAudits(LocalHost host) =>
        host.WithStoreAsync(db => db.AuditEvents.AsNoTracking().Where(e => e.Kind == AuditKinds.ClockRefused).OrderBy(e => e.Sequence).ToListAsync());

    private static Task MakeDueAsync(LocalHost host) =>
        host.WithStoreAsync(async db =>
        {
            var due = host.Now.UtcDateTime.AddSeconds(-1);
            await db.Coupons.Where(c => c.State == Sef.Core.Store.CouponState.Pending).ExecuteUpdateAsync(u => u.SetProperty(c => c.NextRetryAt, due));
            return 0;
        });

    private static Func<int, HttpResponseMessage> AcceptDated(Func<DateTimeOffset> date) => n =>
    {
        var response = FakeAtk.Accept(n);
        response.Headers.Date = date();
        return response;
    };

    [Fact]
    public async Task Clock_BehindLastCoupon_Refused_ClockRejected()
    {
        var directory = LocalHost.NewDirectory();
        var tenant = Guid.NewGuid();
        try
        {
            DateTimeOffset issuedAt;
            Guid register;
            await using (var host = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                register = await host.OnboardedRegisterAsync(1, 1);
                issuedAt = (await Issued(host, register, "first")).IssuedAt;

                host.SetNow(issuedAt.AddMinutes(-10));
                var problem = await Refused(await Post(host, register, "behind"), ProblemCodes.ClockRejected);

                Assert.Contains("earlier than the last fiscal coupon", problem.Message);
                Assert.Equal(1, await CouponCount(host));
            }

            await using (var restarted = await LocalHost.StartAsync(directory: directory, tenantId: tenant))
            {
                restarted.SetNow(issuedAt.AddMinutes(-10));
                var problem = await Refused(await Post(restarted, register, "after-restart"), ProblemCodes.ClockRejected);
                Assert.Contains("earlier than the last fiscal coupon", problem.Message);

                restarted.SetNow(issuedAt.AddSeconds(5));
                await Issued(restarted, register, "corrected");
                Assert.Equal(2, await CouponCount(restarted));
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Clock_JumpBeyondTolerance_Refused_UntilCorrected()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "before");

        host.JumpWall(TimeSpan.FromMinutes(3));
        var problem = await Refused(await Post(host, register, "jumped"), ProblemCodes.ClockRejected);
        Assert.Contains("jumped", problem.Message);
        await Refused(await Post(host, register, "still-jumped"), ProblemCodes.ClockRejected);

        host.JumpWall(TimeSpan.FromMinutes(-3));
        await Issued(host, register, "corrected");
        Assert.Equal(2, await CouponCount(host));
    }

    [Fact]
    public async Task Clock_SmallDriftWithinTolerance_Allowed()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "first");

        host.JumpWall(TimeSpan.FromSeconds(90));
        var second = await Issued(host, register, "drifted");

        host.SetNow(second.IssuedAt.AddMilliseconds(-500));
        await Issued(host, register, "slightly-behind");
        Assert.Equal(3, await CouponCount(host));
    }

    [Fact]
    public async Task Clock_AtkTimeAgrees_Reanchors()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "first");

        host.JumpWall(TimeSpan.FromMinutes(3));
        await Refused(await Post(host, register, "jumped"), ProblemCodes.ClockRejected);

        host.Atk.Respond = AcceptDated(() => host.Now.AddSeconds(-30));
        await MakeDueAsync(host);
        await host.RunSendOnceAsync();
        Assert.Equal(1, host.Atk.Calls);

        await Issued(host, register, "reanchored");
    }

    [Fact]
    public async Task Clock_AtkDriftOverFiveMinutes_Refused()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "first");

        host.Atk.Respond = AcceptDated(() => host.Now.AddMinutes(-6));
        await MakeDueAsync(host);
        await host.RunSendOnceAsync();

        var problem = await Refused(await Post(host, register, "drift"), ProblemCodes.ClockRejected);
        Assert.Contains("ATK", problem.Message);

        host.SetNow(host.Now.AddMinutes(1));
        await Refused(await Post(host, register, "still-drift"), ProblemCodes.ClockRejected);
        Assert.Equal(1, await CouponCount(host));
    }

    [Fact]
    public async Task Clock_RefusalAudited_OncePerTransition()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "first");

        host.JumpWall(TimeSpan.FromMinutes(3));
        await Refused(await Post(host, register, "jump-1"), ProblemCodes.ClockRejected);
        await Refused(await Post(host, register, "jump-2"), ProblemCodes.ClockRejected);

        var once = await ClockAudits(host);
        Assert.Single(once);
        Assert.Equal(host.TenantId, once[0].TenantId);
        Assert.Contains("jumped", once[0].Detail);

        host.JumpWall(TimeSpan.FromMinutes(-3));
        await Issued(host, register, "accepted");
        host.JumpWall(TimeSpan.FromMinutes(3));
        await Refused(await Post(host, register, "jump-3"), ProblemCodes.ClockRejected);

        Assert.Equal(2, (await ClockAudits(host)).Count);
        Assert.Null(await host.WithStoreAsync(db => AuditChain.VerifyAsync(db, host.TenantId, CancellationToken.None)));
        Assert.Equal(2, await CouponCount(host));
    }

    [Fact]
    public async Task Clock_TrainingNotGuarded()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);

        await Issued(host, register, "training-ahead", CouponKind.Training, host.Now.AddMinutes(4));
        await Issued(host, register, "sale-after-training");

        host.JumpWall(TimeSpan.FromMinutes(3));
        await Refused(await Post(host, register, "sale-jumped"), ProblemCodes.ClockRejected);
        await Issued(host, register, "training-jumped", CouponKind.Training);
    }

    [Fact]
    public async Task Replay_SkipsGuard_EvenWhenClockRejected()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var time = host.Now;
        var first = await Issued(host, register, "replayed", time: time);

        host.SetNow(time.AddMinutes(-10));
        await Refused(await Post(host, register, "new-key"), ProblemCodes.ClockRejected);
        var replay = await Post(host, register, "replayed", time: time);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(first, await replay.Content.ReadFromJsonAsync<CouponResponse>(Json));
        Assert.Single(await ClockAudits(host));
    }

    private static Task<HttpResponseMessage> Acknowledge(LocalHost host) => host.Client.PostAsync("/v1/local/clock/acknowledge", null);

    private static Task<List<SefAuditEvent>> Audits(LocalHost host, string kind) =>
        host.WithStoreAsync(db => db.AuditEvents.AsNoTracking().Where(e => e.Kind == kind).OrderBy(e => e.Sequence).ToListAsync());

    [Fact]
    public async Task Clock_ForwardCorrection_EmptyOutbox_RecoversViaAtkObservation()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "slow-clock");

        host.Atk.Respond = AcceptDated(() => host.Now.AddMinutes(10));
        await MakeDueAsync(host);
        await host.RunSendOnceAsync();
        Assert.Equal(0, await host.WithStoreAsync(db => db.Coupons.CountAsync(c => c.State == Sef.Core.Store.CouponState.Pending)));
        var problem = await Refused(await Post(host, register, "drift"), ProblemCodes.ClockRejected);
        Assert.Contains("ATK", problem.Message);

        host.JumpWall(TimeSpan.FromMinutes(10));

        await Issued(host, register, "corrected-forward");
        Assert.Equal(1, host.Atk.Calls);
    }

    [Fact]
    public async Task Clock_ForwardCorrection_RecoversViaAcknowledge_Audited()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "before");

        host.JumpWall(TimeSpan.FromMinutes(10));
        await Refused(await Post(host, register, "jumped"), ProblemCodes.ClockRejected);

        var acknowledged = await Acknowledge(host);
        Assert.Equal(HttpStatusCode.NoContent, acknowledged.StatusCode);
        await Issued(host, register, "after-acknowledge");

        var audit = Assert.Single(await Audits(host, AuditKinds.ClockAcknowledged));
        Assert.Equal(host.TenantId, audit.TenantId);
        Assert.Contains("acknowledged", audit.Detail);
        Assert.Null(await host.WithStoreAsync(db => AuditChain.VerifyAsync(db, host.TenantId, CancellationToken.None)));

        host.JumpWall(TimeSpan.FromMinutes(10));
        await Refused(await Post(host, register, "jumped-again"), ProblemCodes.ClockRejected);
        Assert.Equal(2, (await ClockAudits(host)).Count);
    }

    [Fact]
    public async Task Clock_Acknowledge_DoesNotLowerHighestIssuedAt()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var issued = await Issued(host, register, "latest");

        host.JumpWall(TimeSpan.FromMinutes(-10));
        await Refused(await Post(host, register, "behind"), ProblemCodes.ClockRejected);

        Assert.Equal(HttpStatusCode.NoContent, (await Acknowledge(host)).StatusCode);
        var problem = await Refused(await Post(host, register, "behind-after-acknowledge"), ProblemCodes.ClockRejected);
        Assert.Contains("earlier than the last fiscal coupon", problem.Message);

        host.SetNow(issued.IssuedAt.AddSeconds(5));
        await Issued(host, register, "caught-up");
    }

    [Fact]
    public async Task Clock_PostResumeDelta_Recovers()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        host.Atk.Respond = AcceptDated(() => host.Now);
        await Issued(host, register, "sent-before-sleep");
        await MakeDueAsync(host);
        await host.RunSendOnceAsync();
        await Issued(host, register, "pending-over-sleep");

        host.JumpWall(TimeSpan.FromMinutes(30));
        await Refused(await Post(host, register, "after-resume"), ProblemCodes.ClockRejected);

        await MakeDueAsync(host);
        await host.RunSendOnceAsync();
        Assert.Equal(2, host.Atk.Calls);
        await Issued(host, register, "after-atk-date");

        host.JumpWall(TimeSpan.FromMinutes(30));
        await Refused(await Post(host, register, "second-resume-offline"), ProblemCodes.ClockRejected);
        Assert.Equal(HttpStatusCode.NoContent, (await Acknowledge(host)).StatusCode);
        await Issued(host, register, "after-acknowledge");
    }

    [Fact]
    public async Task Clock_Jump_HealsAfterClockRunsSteadilyForAMinute()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "before");

        host.JumpWall(TimeSpan.FromMinutes(30));
        await Refused(await Post(host, register, "jumped"), ProblemCodes.ClockRejected);
        await Refused(await Post(host, register, "immediately-after"), ProblemCodes.ClockRejected);

        host.SetNow(host.Now.AddSeconds(30));
        await Refused(await Post(host, register, "half-a-minute"), ProblemCodes.ClockRejected);

        host.SetNow(host.Now.AddSeconds(31));
        await Issued(host, register, "healed");
        Assert.Single(await ClockAudits(host));
        var reanchored = Assert.Single(await Audits(host, AuditKinds.ClockReanchored));
        Assert.Contains("steady", reanchored.Detail);
        Assert.Contains("+30.0", reanchored.Detail);
        Assert.Null(await host.WithStoreAsync(db => AuditChain.VerifyAsync(db, host.TenantId, CancellationToken.None)));

        host.JumpWall(TimeSpan.FromMinutes(10));
        await Refused(await Post(host, register, "jumped-again"), ProblemCodes.ClockRejected);
        Assert.Equal(2, (await ClockAudits(host)).Count);
    }

    [Fact]
    public async Task Clock_LargeForwardJump_NeverHealsBySteadiness_AcknowledgeStillWorks()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "before");

        host.JumpWall(TimeSpan.FromDays(30));
        await Refused(await Post(host, register, "jumped"), ProblemCodes.ClockRejected);
        host.SetNow(host.Now.AddSeconds(61));
        await Refused(await Post(host, register, "steady-a-minute"), ProblemCodes.ClockRejected);
        host.SetNow(host.Now.AddMinutes(10));
        await Refused(await Post(host, register, "steady-ten-minutes"), ProblemCodes.ClockRejected);
        Assert.Empty(await Audits(host, AuditKinds.ClockReanchored));

        Assert.Equal(HttpStatusCode.NoContent, (await Acknowledge(host)).StatusCode);
        await Issued(host, register, "after-acknowledge");
    }

    [Fact]
    public async Task Clock_BackwardDayJump_NoCoupons_HealsAfterSteadyMinute_Audited()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);

        host.JumpWall(TimeSpan.FromDays(-1));
        await Refused(await Post(host, register, "jumped-back"), ProblemCodes.ClockRejected);
        host.SetNow(host.Now.AddSeconds(61));
        await Issued(host, register, "healed");

        var reanchored = Assert.Single(await Audits(host, AuditKinds.ClockReanchored));
        Assert.Contains("steady", reanchored.Detail);
    }

    [Fact]
    public async Task Clock_Jump_AnotherChangeRestartsTheSteadyMinute()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issued(host, register, "before");

        host.JumpWall(TimeSpan.FromMinutes(10));
        await Refused(await Post(host, register, "jumped"), ProblemCodes.ClockRejected);

        host.SetNow(host.Now.AddSeconds(40));
        host.JumpWall(TimeSpan.FromMinutes(-7));
        await Refused(await Post(host, register, "corrected-partly"), ProblemCodes.ClockRejected);

        host.SetNow(host.Now.AddSeconds(40));
        await Refused(await Post(host, register, "forty-seconds-steady"), ProblemCodes.ClockRejected);

        host.SetNow(host.Now.AddSeconds(21));
        await Issued(host, register, "steady-for-a-minute");
    }

    [Fact]
    public async Task Clock_BehindLastCoupon_NeverHealsBySteadiness_FloorKept()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var issued = await Issued(host, register, "latest");

        host.JumpWall(TimeSpan.FromMinutes(-10));
        await Refused(await Post(host, register, "behind"), ProblemCodes.ClockRejected);

        host.SetNow(host.Now.AddMinutes(5));
        var problem = await Refused(await Post(host, register, "behind-five-minutes-later"), ProblemCodes.ClockRejected);
        Assert.Contains("earlier than the last fiscal coupon", problem.Message);

        host.SetNow(issued.IssuedAt.AddSeconds(-30));
        problem = await Refused(await Post(host, register, "still-behind"), ProblemCodes.ClockRejected);
        Assert.Contains("earlier than the last fiscal coupon", problem.Message);

        host.SetNow(issued.IssuedAt.AddSeconds(5));
        await Refused(await Post(host, register, "caught-up-but-jumped"), ProblemCodes.ClockRejected);
        host.SetNow(host.Now.AddSeconds(61));
        var healed = await Issued(host, register, "caught-up");
        Assert.True(healed.IssuedAt > issued.IssuedAt);
    }

    [Fact]
    public async Task Clock_AnchoredAtStartup()
    {
        await using var host = await LocalHost.StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);

        host.JumpWall(TimeSpan.FromMinutes(3));

        await Refused(await Post(host, register, "first-ever"), ProblemCodes.ClockRejected);
    }

    [Fact]
    public void Signed_NeverThrows()
    {
        var clock = MutableClock.StartingNow();
        var mono = new LinkedMonotonicClock(clock);
        var guard = new LocalSigningGuard(new ClockGuard(clock, mono, new ClockGuardOptions(), NullLogger<ClockGuard>.Instance),
            NullLogger<LocalSigningGuard>.Instance);
        mono.Fail = true;

        var thrown = Record.Exception(() => guard.Signed(Guid.NewGuid(), clock.Now));

        Assert.Null(thrown);
    }
}
