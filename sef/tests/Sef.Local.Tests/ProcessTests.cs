using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sef.Client;
using Sef.Contracts;
using Sef.Fiscal.Xk.Issuing;
using Xunit.Abstractions;

namespace Sef.Local.Tests;

[CollectionDefinition("Process", DisableParallelization = true)]
public sealed class ProcessCollection;

[Collection("Process")]
[Trait("Category", "Process")]
public class ProcessTests(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(120);

    private static IssueCouponRequest Sale(Guid registerId, string key) => new(
        key, registerId, CouponKind.Sale, DateTimeOffset.UtcNow, "operator-1",
        [new IssueLine("Kafe", 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);

    private static async Task<Guid> OnboardAsync(LocalProcess process)
    {
        var sef = process.Sef;
        await sef.BindLocalTenantAsync(Guid.NewGuid(), CancellationToken.None);
        var created = await sef.CreateRegisterAsync(new CreateRegisterRequest(1, 1, 811234567UL, "811234567", "Prishtine"), CancellationToken.None);
        var verified = await sef.VerifyRegisterAsync(created.Id, CancellationToken.None);
        RegisterResponse onboarded;
        try
        {
            onboarded = await sef.OnboardRegisterAsync(created.Id, new OnboardRegisterRequest(verified.VerificationCode, verified.BusinessName), CancellationToken.None);
        }
        catch (SefUnavailableException ex)
        {
            throw new InvalidOperationException($"{ex.Message}{Environment.NewLine}{process.RecentOutput}", ex);
        }
        Assert.True(onboarded.KeyAvailable);
        Assert.NotNull(onboarded.CertificatePem);
        return created.Id;
    }

    private static async Task<(HttpStatusCode Status, CouponResponse? Body)> PostAsync(HttpClient http, IssueCouponRequest request)
    {
        var response = await http.PostAsJsonAsync("/v1/coupons", request, Json);
        return (response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<CouponResponse>(Json) : null);
    }

    private static async Task<CouponResponse> IssueAsync(LocalProcess process, Guid register, string key)
    {
        var (status, body) = await PostAsync(process.Http, Sale(register, key));
        Assert.Equal(HttpStatusCode.Created, status);
        return body!;
    }

    private static DateOnly KosovoDay() => DateOnly.FromDateTime(KosovoTime.LocalTime(DateTime.UtcNow));

    private static void MakeDue(string directory)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "sef.db")};Default Timeout=30;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE coupons SET \"NextRetryAt\" = '2000-01-01 00:00:00' WHERE \"State\" = 'Pending'";
        command.ExecuteNonQuery();
    }

    private static async Task<T> UntilAsync<T>(Func<Task<T>> probe, Func<T, bool> done, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        T last = await probe();
        while (!done(last))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(500);
            last = await probe();
        }
        return last;
    }

    [Fact]
    public async Task Crash_KillAfterIssueResponse_CouponSurvivesRestart()
    {
        await using var atk = await FakeAtkServer.StartAsync();
        await using var process = await LocalProcess.StartAsync(atk);
        var register = await OnboardAsync(process);

        var issued = await IssueAsync(process, register, "crash-after-issue");
        await process.KillAsync();
        await process.StartAgainAsync();

        var found = await process.Sef.GetCouponByKeyAsync("crash-after-issue", CancellationToken.None);
        Assert.Equal(issued.CouponId, found.CouponId);
        Assert.Equal(issued.Id, found.Id);
        Assert.Equal(issued.Signature, found.Signature);
        Assert.Equal(issued.Details, found.Details);
        Assert.Equal(issued.QrCode, found.QrCode);
        Assert.Equal(CouponState.Pending, found.State);
    }

    [Fact]
    public async Task Restart_SameIdempotencyKey_ReturnsSameCoupon()
    {
        await using var atk = await FakeAtkServer.StartAsync();
        await using var process = await LocalProcess.StartAsync(atk);
        var register = await OnboardAsync(process);
        var request = Sale(register, "restart-same-key");
        var first = await process.Sef.IssueCouponAsync(request, CancellationToken.None);
        Assert.False(first.Replayed);

        await process.KillAsync();
        await process.StartAgainAsync();
        var again = await process.Sef.IssueCouponAsync(request, CancellationToken.None);

        Assert.True(again.Replayed);
        Assert.Equal(first.Coupon.Id, again.Coupon.Id);
        Assert.Equal(first.Coupon.CouponId, again.Coupon.CouponId);
        Assert.Equal(first.Coupon.DailyNumber, again.Coupon.DailyNumber);
        Assert.Equal(first.Coupon.Signature, again.Coupon.Signature);
        var listed = await process.Sef.ListCouponsAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), 1, 50, CancellationToken.None);
        Assert.Equal(1, listed.Total);
    }

    [Fact]
    public async Task Crash_KillDuringSend_SentAfterRestart_AcceptedOnce()
    {
        await using var atk = await FakeAtkServer.StartAsync();
        await using var process = await LocalProcess.StartAsync(atk);
        var register = await OnboardAsync(process);
        var hold = atk.HoldNext();
        var issued = await IssueAsync(process, register, "crash-during-send");
        MakeDue(process.Directory);

        Assert.Same(hold.Entered, await Task.WhenAny(hold.Entered, Task.Delay(Wait)));
        await process.KillAsync();
        Assert.Equal(1, atk.SendsFor(issued.Details));

        MakeDue(process.Directory);
        await process.StartAgainAsync();
        var final = await UntilAsync(() => process.Sef.GetCouponByKeyAsync("crash-during-send", CancellationToken.None),
            c => c.State is CouponState.Accepted or CouponState.Rejected, "the restarted process to settle the coupon");

        output.WriteLine($"ATK send count for the coupon: {atk.SendsFor(issued.Details)}");
        Assert.Equal(CouponState.Accepted, final.State);
        Assert.NotNull(final.AtkTransactionNo);
        Assert.Equal(issued.CouponId, final.CouponId);
        Assert.Equal(2, atk.SendsFor(issued.Details));
        var listed = await process.Sef.ListCouponsAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), 1, 50, CancellationToken.None);
        Assert.Equal(1, listed.Total);
        Assert.Equal(issued.Id, Assert.Single(listed.Items).Id);
    }

    [Fact]
    public async Task SecondProcess_SameDataDir_RefusedByLock()
    {
        await using var atk = await FakeAtkServer.StartAsync();
        await using var first = await LocalProcess.StartAsync(atk);
        var register = await OnboardAsync(first);
        await IssueAsync(first, register, "before-second");

        await using var second = await LocalProcess.StartAsync(atk, first.Directory, first.Token, waitHealthy: false);
        var exit = await second.WaitForExitAsync();

        Assert.Equal(75, exit);
        Assert.NotEmpty(second.RawOutput);
        Assert.DoesNotContain(first.Token, second.RawOutput);
        Assert.DoesNotContain(first.Token, first.RawOutput);
        var after = await IssueAsync(first, register, "after-second");
        Assert.Equal(2, (await first.Sef.ListCouponsAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), 1, 50, CancellationToken.None)).Total);
        Assert.Equal(CouponIds.CouponIdFor(1, 1, 2), after.CouponId);
    }

    [Fact]
    public async Task ConcurrentTills_FourClientsHundredSales_GaplessNoErrors()
    {
        await using var atk = await FakeAtkServer.StartAsync();
        await using var process = await LocalProcess.StartAsync(atk);
        var register = await OnboardAsync(process);
        var clients = Enumerable.Range(0, 4).Select(_ => process.NewClient()).ToList();
        var day = KosovoDay();
        try
        {
            var watch = Stopwatch.StartNew();
            var tills = clients.Select((client, till) => Task.Run(async () =>
            {
                var results = new List<(HttpStatusCode Status, CouponResponse? Body)>();
                for (var sale = 0; sale < 25; sale++) results.Add(await PostAsync(client, Sale(register, $"till-{till}-sale-{sale}")));
                return results;
            })).ToList();
            var all = (await Task.WhenAll(tills).WaitAsync(TimeSpan.FromSeconds(120))).SelectMany(r => r).ToList();
            watch.Stop();
            Assert.True(day == KosovoDay(), "The test crossed Kosovo midnight; the daily numbering restarted. Re-run.");
            output.WriteLine($"100 sales over 4 tills took {watch.Elapsed.TotalSeconds:0.00} s");

            Assert.Equal(100, all.Count);
            Assert.All(all, r => Assert.Equal(HttpStatusCode.Created, r.Status));
            var first = CouponIds.CouponIdFor(1, 1, 1);
            Assert.Equal(Enumerable.Range(0, 100).Select(n => first + n), all.Select(r => r.Body!.CouponId).Order());
            Assert.Equal(Enumerable.Range(1, 100), all.Select(r => r.Body!.DailyNumber).Order());
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    [Fact]
    public async Task StartFailure_KillsProcessTreeAndRemovesDirectory()
    {
        await using var atk = await FakeAtkServer.StartAsync();
        LocalProcess? created = null;

        await Assert.ThrowsAsync<TimeoutException>(() =>
            LocalProcess.StartAsync(atk, startTimeout: TimeSpan.FromMilliseconds(1), onCreated: p => created = p));

        Assert.NotNull(created);
        Assert.NotEqual(0, created.Pid);
        Assert.False(System.IO.Directory.Exists(created.Directory));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(created.Pid));
    }
}
