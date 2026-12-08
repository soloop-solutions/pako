using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Sef.Contracts;
using Sef.Fiscal.Xk.Issuing;

namespace Sef.Tests;

public class CloudParityTests
{
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly string[] Masked =
        ["id", "verificationNo", "signature", "qrCode", "details", "hash", "prevHash", "certificateNotAfter", "certificateThumbprint", "certificatePem"];

    public static JsonNode? Normalize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (Masked.Contains(key) && obj[key] is JsonValue) obj[key] = JsonValue.Create("*");
                    else Normalize(obj[key]);
                }
                return obj;
            case JsonArray array:
                foreach (var item in array) Normalize(item);
                return array;
            default:
                return node;
        }
    }

    private static string GoldenPath(string name, [CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "Golden", name);

    private static void Verify(string name, string actual)
    {
        var path = GoldenPath(name);
        if (!File.Exists(path))
        {
            Assert.True(Environment.GetEnvironmentVariable("PARITY_RECORD") == "1",
                $"Golden file {path} is missing. Re-run with PARITY_RECORD=1 to record it, then review and commit it.");
            File.WriteAllText(path, actual, new UTF8Encoding(false));
            return;
        }
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));
    }

    private static IssueCouponRequest Sale(Guid registerId, string key, decimal price = 1.50m) => new(
        key, registerId, CouponKind.Sale, Start, "operator-1",
        [new IssueLine("Kafe", 2m, price, 2m * price, "E", "TT", "ITEM-001", "cope")],
        [new IssuePayment(PaymentKind.Cash, 2m * price)], null, 0m);

    private static async Task<JsonObject> Step(List<JsonNode> transcript, string name, Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        var step = new JsonObject
        {
            ["step"] = name,
            ["status"] = (int)response.StatusCode,
            ["body"] = Normalize(string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text)),
        };
        transcript.Add(step);
        return step;
    }

    [Fact]
    public async Task Scenario_TranscriptMatchesGolden()
    {
        var clock = new MutableClock(Start);
        var atk = new FakeAtk();
        atk.Respond = n => n switch
        {
            1 => FakeAtk.Unavailable(),
            2 => FakeAtk.Reject("invalid signature"),
            3 => FakeAtk.Accept(n),
            _ => FakeAtk.Accept(n),
        };
        await using var api = await SefApi.CreateAsync(clock, atk);
        var tenant = Guid.NewGuid();
        var register = await api.AddRegisterAsync(tenant);
        var client = api.ClientFor(tenant);
        var transcript = new List<JsonNode>();

        await Step(transcript, "issue sale", client.PostAsJsonAsync("/v1/coupons", Sale(register.Id, "sale-1"), Web));
        await Step(transcript, "replay same key", client.PostAsJsonAsync("/v1/coupons", Sale(register.Id, "sale-1"), Web));
        await Step(transcript, "same key other payload", client.PostAsJsonAsync("/v1/coupons", Sale(register.Id, "sale-1", 9m), Web));
        var cancelRequest = Sale(register.Id, "cancel-1") with { Kind = CouponKind.Cancel, ReferenceCouponId = CouponIds.CouponIdFor(1, 1, 1) };
        await Step(transcript, "issue cancel", client.PostAsJsonAsync("/v1/coupons", cancelRequest, Web));
        var cancelRow = await FindAsync(api, "cancel-1");
        await Step(transcript, "list", client.GetAsync("/v1/coupons?from=2026-12-01T00:00:00Z&to=2026-12-02T00:00:00Z"));
        await Step(transcript, "by key", client.GetAsync("/v1/coupons/by-key/sale-1"));
        await Step(transcript, "rejected list (empty)", client.GetAsync("/v1/coupons/rejected"));
        await Step(transcript, "retry cancel", client.PostAsync($"/v1/coupons/{cancelRow.Id}/retry", null));

        await api.NewJob().RunOnceAsync(CancellationToken.None);
        transcript.Add(await SnapshotAsync(api, "send job at +0"));
        clock.Now = Start.AddSeconds(61);
        await api.NewJob().RunOnceAsync(CancellationToken.None);
        transcript.Add(await SnapshotAsync(api, "send job at +61s"));
        clock.Now = Start.AddSeconds(61).AddMinutes(6);
        await api.NewJob().RunOnceAsync(CancellationToken.None);
        transcript.Add(await SnapshotAsync(api, "send job at +6min"));

        await Step(transcript, "rejected list", client.GetAsync("/v1/coupons/rejected"));
        await Step(transcript, "retry rejected cancel", client.PostAsync($"/v1/coupons/{cancelRow.Id}/retry", null));
        await Step(transcript, "numbering floor", client.PutAsJsonAsync($"/v1/registers/{register.Id}/numbering-floor",
            new NumberingFloorRequest(CouponIds.CouponIdFor(1, 1, 1) + 500, 9, DateOnly.FromDateTime(Start.UtcDateTime)), Web));
        transcript.Add(await SnapshotAsync(api, "final state"));
        transcript.Add(new JsonObject { ["step"] = "atk calls", ["count"] = atk.Calls });

        Verify("cloud-scenario.json", new JsonArray(transcript.ToArray()).ToJsonString(Pretty) + "\n");
        await AssertAtkPayloadsAsync(api, atk);
        await AssertAuditChainedAsync(api);
    }

    private static async Task AssertAtkPayloadsAsync(SefApi api, FakeAtk atk)
    {
        await using var db = api.Database.CreateContext();
        var stored = await db.Coupons.AsNoTracking().ToDictionaryAsync(c => c.PosCouponDetails, c => c.Kind);
        var sent = atk.SentDetails;
        Assert.Equal(atk.Calls, sent.Count);
        Assert.All(sent, details => Assert.True(stored.ContainsKey(details), "ATK was sent details that no stored coupon holds."));
        Assert.Equal(["Cancel", "Cancel", "Sale", "Cancel"], sent.Select(details => stored[details]).ToArray());
    }

    private static async Task AssertAuditChainedAsync(SefApi api)
    {
        await using var db = api.Database.CreateContext();
        var audit = await db.AuditEvents.AsNoTracking().OrderBy(e => e.Sequence).ToListAsync();
        Assert.NotEmpty(audit);
        for (var i = 1; i < audit.Count; i++) Assert.Equal(audit[i - 1].Hash, audit[i].PrevHash);
    }

    [Fact]
    public async Task OpenApi_MatchesGolden()
    {
        await using var api = await SefApi.CreateAsync();
        var response = await api.AnonymousClient().GetAsync("/openapi/v1.json");
        response.EnsureSuccessStatusCode();
        var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Verify("openapi-v1.json", document.ToJsonString(Pretty) + "\n");
    }

    private static async Task<Sef.Cloud.Data.SefCoupon> FindAsync(SefApi api, string key)
    {
        await using var db = api.Database.CreateContext();
        return await db.Coupons.AsNoTracking().SingleAsync(c => c.IdempotencyKey == key);
    }

    private static async Task<JsonObject> SnapshotAsync(SefApi api, string name)
    {
        await using var db = api.Database.CreateContext();
        var coupons = await db.Coupons.AsNoTracking().OrderBy(c => c.CouponId).ToListAsync();
        var byId = coupons.ToDictionary(c => c.CouponId, c => c.Kind);
        var log = await db.TransmissionLog.AsNoTracking().OrderBy(l => l.CouponId).ThenBy(l => l.AttemptNumber).ToListAsync();
        var audit = await db.AuditEvents.AsNoTracking().OrderBy(e => e.Sequence).ToListAsync();
        return new JsonObject
        {
            ["step"] = name,
            ["coupons"] = new JsonArray(coupons.Select(c => (JsonNode)new JsonObject
            {
                ["kind"] = c.Kind, ["state"] = c.State.ToString(), ["attempts"] = c.Attempts,
                ["nextRetryAt"] = c.NextRetryAt is { } at ? at.ToString("O") : null,
            }).ToArray()),
            ["transmissionLog"] = new JsonArray(log.Select(l => (JsonNode)new JsonObject
            {
                ["kind"] = byId[l.CouponId], ["result"] = l.Result.ToString(), ["attemptNumber"] = l.AttemptNumber,
            }).ToArray()),
            ["audit"] = new JsonArray(audit.Select(e => (JsonNode)new JsonObject { ["sequence"] = e.Sequence, ["kind"] = e.Kind }).ToArray()),
        };
    }
}
