using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sef.Contracts;
using Sef.Core.Sending;
using Sef.Core.Store;
using Sef.Fiscal.Xk.Issuing;
using DataState = Sef.Core.Store.CouponState;

namespace Sef.Conformance;

public abstract class SefHostConformance
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    protected abstract Task<ISefHost> StartAsync();

    public static IEnumerable<object[]> SignedColumnNames => SignedColumns.Coupons.Select(c => new object[] { c });

    private static IssueCouponRequest Sale(Guid registerId, DateTimeOffset time, string key, CouponKind kind = CouponKind.Sale, string item = "Kafe") => new(
        key, registerId, kind, time, "operator-1",
        [new IssueLine(item, 2m, 1.50m, 3.00m, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, 3.00m)], null, 0m);

    private static async Task<(HttpStatusCode Status, CouponResponse? Body)> Post(HttpClient client, IssueCouponRequest request)
    {
        var response = await client.PostAsJsonAsync("/v1/coupons", request, Json);
        var body = response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<CouponResponse>(Json) : null;
        return (response.StatusCode, body);
    }

    private static async Task<CouponResponse> Issue(ISefHost host, Guid registerId, string key, CouponKind kind = CouponKind.Sale)
    {
        var (status, body) = await Post(host.Client, Sale(registerId, host.Now, key, kind));
        Assert.Equal(HttpStatusCode.Created, status);
        return body!;
    }

    private static Task<List<SefCoupon>> Rows(ISefHost host) =>
        host.WithStoreAsync(db => db.Coupons.AsNoTracking().OrderBy(c => c.IssuedAt).ThenBy(c => c.CouponId).ToListAsync());

    private static Task<RejectedCouponListResponse> Rejected(ISefHost host) =>
        host.Client.GetFromJsonAsync<RejectedCouponListResponse>("/v1/coupons/rejected", Json)!;

    private static async Task AssertCouponUntouched(ISefHost host, CouponResponse issued)
    {
        var stored = await host.Client.GetFromJsonAsync<CouponResponse>($"/v1/coupons/{issued.Id}", Json);
        Assert.Equal(issued, stored);
    }

    [Fact]
    public async Task Issue_SameKeySamePayload_ReturnsSameCoupon()
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var request = Sale(register, host.Now, "same-key");

        var first = await Post(host.Client, request);
        var second = await Post(host.Client, request);

        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal(HttpStatusCode.OK, second.Status);
        Assert.Equal(first.Body, second.Body);
        Assert.Single(await Rows(host));
    }

    [Fact]
    public async Task Issue_SameKeyDifferentPayload_409_DuplicateKeyDifferentPayload()
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        Assert.Equal(HttpStatusCode.Created, (await Post(host.Client, Sale(register, host.Now, "same-key"))).Status);

        var response = await host.Client.PostAsJsonAsync("/v1/coupons", Sale(register, host.Now, "same-key", item: "Caj"), Json);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemResponse>(Json);
        Assert.Equal(ProblemCodes.DuplicateKeyDifferentPayload, problem!.Code);
        Assert.Single(await Rows(host));
    }

    [Fact]
    public async Task Issue_TwentyConcurrent_GaplessCouponIdsAndDailyNumbers()
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var first = CouponIds.CouponIdFor(1, 1, 1);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(n => Post(host.Client, Sale(register, host.Now, $"parallel-{n}"))));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.Created, r.Status));
        Assert.Equal(Enumerable.Range(0, 20).Select(n => first + n), results.Select(r => r.Body!.CouponId).Order());
        Assert.Equal(Enumerable.Range(1, 20), results.Select(r => r.Body!.DailyNumber).Order());
    }

    [Fact]
    public async Task Issue_StartsAboveNumberingFloor_FloorNeverLowered()
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var first = CouponIds.CouponIdFor(1, 1, 1);
        var today = DateOnly.FromDateTime(KosovoTime.LocalTime(host.Now.UtcDateTime));

        var raised = await host.Client.PutAsJsonAsync($"/v1/registers/{register}/numbering-floor", new NumberingFloorRequest(first + 500, 9, today), Json);
        Assert.Equal(HttpStatusCode.OK, raised.StatusCode);
        var one = await Issue(host, register, "after-floor-1");
        var lowered = await host.Client.PutAsJsonAsync($"/v1/registers/{register}/numbering-floor", new NumberingFloorRequest(first + 499, 9, today), Json);
        var two = await Issue(host, register, "after-floor-2");

        Assert.Equal((first + 501, 10), (one.CouponId, one.DailyNumber));
        Assert.Equal(HttpStatusCode.Conflict, lowered.StatusCode);
        Assert.Equal(ProblemCodes.Validation, (await lowered.Content.ReadFromJsonAsync<ProblemResponse>(Json))!.Code);
        Assert.Equal((first + 502, 11), (two.CouponId, two.DailyNumber));
    }

    public const string WriteOnceFragment = "write-once";

    private static Task<string?> ReadColumn(ISefHost host, string table, string column, Guid id) =>
        host.WithStoreAsync(db => db.Database
            .SqlQueryRaw<string>("SELECT CAST(\"" + column + "\" AS TEXT) AS \"Value\" FROM " + table + " WHERE \"Id\" = {0}", id)
            .SingleOrDefaultAsync());

    [Theory]
    [MemberData(nameof(SignedColumnNames))]
    public async Task Coupon_UpdateOfSignedColumn_Refused(string column)
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var otherRegister = await host.OnboardedRegisterAsync(1, 2);
        var issued = await Issue(host, register, "signed");
        var columnName = await host.WithStoreAsync(db => Task.FromResult(db.Model.FindEntityType(typeof(SefCoupon))!.FindProperty(column)!.GetColumnName()));
        var before = await ReadColumn(host, host.CouponsTable, columnName, issued.Id);

        var attempts = await host.WithStoreAsync(db => db.Database.ExecuteSqlRawAsync(
            "UPDATE " + host.CouponsTable + " SET \"Attempts\" = {0} WHERE \"Id\" = {1}", 3, issued.Id));
        Assert.Equal(1, attempts);
        Assert.Equal("3", await ReadColumn(host, host.CouponsTable, "Attempts", issued.Id));

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => host.WithStoreAsync(async db =>
        {
            var property = db.Model.FindEntityType(typeof(SefCoupon))!.FindProperty(column)!;
            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            object value = column == nameof(SefCoupon.RegisterId) ? otherRegister
                : type == typeof(Guid) ? Guid.NewGuid()
                : type == typeof(long) ? 987654321L
                : type == typeof(int) ? 987654
                : type == typeof(DateTime) ? DateTime.UtcNow.AddYears(1)
                : "tampered";
            return await db.Database.ExecuteSqlRawAsync(
                "UPDATE " + host.CouponsTable + " SET \"" + property.GetColumnName() + "\" = {0} WHERE \"Id\" = {1}", value, issued.Id);
        }));

        Assert.Contains(WriteOnceFragment, refused.Message);
        Assert.Equal(before, await ReadColumn(host, host.CouponsTable, columnName, issued.Id));
        await AssertCouponUntouched(host, issued);
    }

    [Fact]
    public async Task Coupon_Delete_Refused()
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var issued = await Issue(host, register, "undeletable");

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => host.WithStoreAsync(db =>
            db.Database.ExecuteSqlRawAsync("DELETE FROM " + host.CouponsTable + " WHERE \"Id\" = {0}", issued.Id)));

        Assert.Contains(WriteOnceFragment, refused.Message);
        Assert.Equal(issued.Id.ToString(), (await ReadColumn(host, host.CouponsTable, "Id", issued.Id))?.ToLowerInvariant());
        await AssertCouponUntouched(host, issued);
    }

    [Fact]
    public async Task AuditEvent_UpdateOrDelete_Refused()
    {
        await using var host = await StartAsync();
        await Rejected(host);
        var before = await host.WithStoreAsync(db => db.AuditEvents.AsNoTracking().ToListAsync());
        Assert.NotEmpty(before);

        string[] statements =
        [
            "UPDATE " + host.AuditEventsTable + " SET \"Detail\" = 'rewritten'",
            "DELETE FROM " + host.AuditEventsTable,
        ];
        foreach (var sql in statements)
        {
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => host.WithStoreAsync(db => db.Database.ExecuteSqlRawAsync(sql)));
            Assert.Contains(WriteOnceFragment, refused.Message);
        }

        await Rejected(host);
        var after = await host.WithStoreAsync(db => db.AuditEvents.AsNoTracking().OrderBy(e => e.Sequence).ToListAsync());
        Assert.Equal(before.Count + 1, after.Count);
        Assert.Equal(before.OrderBy(e => e.Sequence).Select(e => (e.Id, e.Detail, e.Hash)), after.Take(before.Count).Select(e => (e.Id, e.Detail, e.Hash)));
    }

    [Fact]
    public async Task AuditChain_VerifiesAfterReload()
    {
        await using var host = await StartAsync();
        for (var n = 0; n < 5; n++) await Rejected(host);

        var events = await host.WithStoreAsync(db => db.AuditEvents.AsNoTracking().Where(e => e.TenantId == host.TenantId).ToListAsync());
        var broken = await host.WithStoreAsync(db => AuditChain.VerifyAsync(db, host.TenantId, CancellationToken.None));

        Assert.Equal(Enumerable.Range(1, 5).Select(n => (long)n), events.Select(e => e.Sequence).Order());
        Assert.Null(broken);
    }

    [Fact]
    public async Task Outbox_SendsOldestFirst_BacksOff_1_5_15_60()
    {
        await using var host = await StartAsync();
        host.Atk.Respond = _ => FakeAtk.Unavailable();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var start = host.Now;
        var details = new List<string>();
        for (var n = 0; n < 3; n++)
        {
            host.SetNow(start.AddSeconds(n * 10));
            details.Add((await Issue(host, register, $"order-{n}")).Details);
        }
        int[] backoff = [1, 5, 15, 60, 60, 60];
        host.SetNow(start.AddSeconds(20) + SendPolicy.Grace);

        for (var attempt = 1; attempt <= backoff.Length; attempt++)
        {
            await host.RunSendOnceAsync();
            Assert.Equal(3 * attempt, host.Atk.Calls);
            var rows = await Rows(host);
            Assert.All(rows, r => Assert.Equal((DataState.Pending, attempt, host.Now.UtcDateTime.AddMinutes(backoff[attempt - 1])), (r.State, r.Attempts, r.NextRetryAt)));
            host.SetNow(host.Now.AddMinutes(backoff[attempt - 1] - 1));
            await host.RunSendOnceAsync();
            Assert.Equal(3 * attempt, host.Atk.Calls);
            host.SetNow(host.Now.AddMinutes(1));
        }

        Assert.Equal(details, host.Atk.SentDetails.Take(3));
    }

    [Fact]
    public async Task Outbox_Rejected_GoesToQueue_NeverRetried()
    {
        await using var host = await StartAsync();
        host.Atk.Respond = _ => FakeAtk.Reject("invalid signature");
        var register = await host.OnboardedRegisterAsync(1, 1);
        var issued = await Issue(host, register, "rejected");
        host.SetNow(host.Now + SendPolicy.Grace);

        await host.RunSendOnceAsync();
        for (var n = 0; n < 10; n++)
        {
            host.SetNow(host.Now.AddHours(1));
            await host.RunSendOnceAsync();
        }

        Assert.Equal(1, host.Atk.Calls);
        var queued = Assert.Single((await Rejected(host)).Items);
        Assert.Equal((issued.Id, Sef.Contracts.CouponState.Rejected, "invalid signature"), (queued.Id, queued.State, queued.AtkError));
        var row = Assert.Single(await Rows(host));
        Assert.Equal((DataState.Rejected, 1), (row.State, row.Attempts));
        Assert.Null(row.NextRetryAt);
    }

    [Fact]
    public async Task Outbox_PoisonCouponDoesNotStarveOthers()
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var start = host.Now;
        var poison = string.Empty;
        for (var n = 0; n < 26; n++)
        {
            host.SetNow(start.AddSeconds(n));
            var issued = await Issue(host, register, $"poison-{n}");
            if (n == 0) poison = issued.Details;
        }
        host.Atk.RespondFor = (details, n) => details == poison ? FakeAtk.Status(500) : FakeAtk.Accept(n);
        host.SetNow(start.AddSeconds(25) + SendPolicy.Grace);

        await host.RunSendOnceAsync();
        await host.RunSendOnceAsync();

        var rows = await Rows(host);
        var stuck = Assert.Single(rows, r => r.PosCouponDetails == poison);
        Assert.Equal((DataState.Pending, 1), (stuck.State, stuck.Attempts));
        var others = rows.Where(r => r.PosCouponDetails != poison).ToList();
        Assert.Equal(25, others.Count);
        Assert.All(others, r => Assert.Equal(DataState.Accepted, r.State));
        Assert.Equal(1, host.Atk.CallsFor(poison));
    }

    [Fact]
    public async Task Outbox_AtkHangs_IssueStillReturnsFast()
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        await Issue(host, register, "hanging");
        host.SetNow(host.Now + SendPolicy.Grace);
        host.Atk.Delay = TimeSpan.FromSeconds(5);

        var sending = Task.Run(host.RunSendOnceAsync);
        var waited = Stopwatch.StartNew();
        while (host.Atk.Calls == 0 && waited.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(10);
        Assert.Equal(1, host.Atk.Calls);
        var timer = Stopwatch.StartNew();
        var issued = await Post(host.Client, Sale(register, host.Now, "during-send"));
        timer.Stop();
        Assert.False(sending.IsCompleted);
        await sending;

        Assert.Equal(HttpStatusCode.Created, issued.Status);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"Issue took {timer.Elapsed}.");
    }

    [Fact]
    public async Task Training_NeverSent()
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var issued = await Issue(host, register, "training", CouponKind.Training);

        for (var n = 0; n < 3; n++)
        {
            host.SetNow(host.Now.AddDays(1));
            await host.RunSendOnceAsync();
        }

        Assert.Equal(0, host.Atk.Calls);
        Assert.Equal(Sef.Contracts.CouponState.NotSent, issued.State);
        var row = Assert.Single(await Rows(host));
        Assert.Equal((DataState.NotSent, 0), (row.State, row.Attempts));
    }

    private static SefCoupon Seeded(ISefHost host, Guid registerId, long couponId, DateTime issuedAt, DataState state, string kind = "Sale") => new()
    {
        Id = Guid.NewGuid(), TenantId = host.TenantId, RegisterId = registerId, IdempotencyKey = $"seed-{couponId}", RequestHash = "h", Kind = kind,
        CouponId = couponId, DailyNumber = (int)couponId, VerificationNo = "V", IssuedAt = issuedAt, PosCouponDetails = "d", Signature = "s", QrCode = "q",
        State = state, SendBy = state == DataState.Pending ? issuedAt + SendPolicy.OfflineDeadline : null,
    };

    [Fact]
    public async Task OutboxStatus_BandsAt24h_36h_48h()
    {
        await using var host = await StartAsync();
        var register = await host.OnboardedRegisterAsync(1, 1);
        var now = host.Now.UtcDateTime;
        await host.WithStoreAsync(async db =>
        {
            db.Coupons.AddRange(
                Seeded(host, register, 9001, now.AddHours(-23), DataState.Pending),
                Seeded(host, register, 9002, now.AddHours(-25), DataState.Pending),
                Seeded(host, register, 9003, now.AddHours(-37), DataState.Pending),
                Seeded(host, register, 9004, now.AddHours(-49), DataState.Pending),
                Seeded(host, register, 9005, now.AddHours(-30), DataState.Rejected),
                Seeded(host, register, 9006, now.AddHours(-60), DataState.NotSent, "Training"),
                Seeded(host, register, 9007, now.AddHours(-60), DataState.Accepted));
            await db.SaveChangesAsync();
            return 0;
        });

        var response = await host.Client.GetAsync("/v1/outbox/status");
        var status = await response.Content.ReadFromJsonAsync<OutboxStatusResponse>(Json);
        var body = await response.Content.ReadAsStringAsync();
        var audits = await host.WithStoreAsync(db => db.AuditEvents.AsNoTracking().CountAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new OutboxStatusResponse(4, new DateTimeOffset(now.AddHours(-49), TimeSpan.Zero), 1, 1, 1, 1), status);
        Assert.DoesNotContain("signature", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("details", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, audits);
    }
}
