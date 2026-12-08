using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sef.Cloud.Auth;
using Sef.Cloud.Services;
using Sef.Contracts;
using Sef.Core.Store;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Issuing;

namespace Sef.Tests;

public class AuditChainTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly string Genesis = new('0', 64);

    private static SefAuditEvent Event(Guid tenant, string detail, Guid? credential = null, Guid? register = null) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenant, Kind = AuditKinds.CouponRetried, At = DateTime.UtcNow, Detail = detail,
        CredentialId = credential, RegisterId = register,
    };

    private static async Task WriteAsync(SefApi api, params SefAuditEvent[] events)
    {
        await using var db = api.Database.CreateContext();
        db.AuditEvents.AddRange(events);
        await db.SaveChangesAsync();
    }

    private static async Task<List<SefAuditEvent>> ChainAsync(SefApi api, Guid tenant)
    {
        await using var db = api.Database.CreateContext();
        return await db.AuditEvents.AsNoTracking().Where(e => e.TenantId == tenant).OrderBy(e => e.Sequence).ToListAsync();
    }

    private static async Task<(int Code, string Output)> VerifyCliAsync(SefApi api, Guid tenant, string environment = "Production")
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await CredentialCli.RunAsync(["verify-audit", "--tenant", tenant.ToString()], api.Database.ConnectionString, environment, output, error);
        return (code, (output + "\n" + error).Trim());
    }

    private static async Task TamperAsync(SefApi api, string sql)
    {
        await using var connection = new NpgsqlConnection(api.Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "ALTER TABLE sef.audit_events DISABLE TRIGGER trg_sef_audit_events_write_once; " + sql +
            "; ALTER TABLE sef.audit_events ENABLE TRIGGER trg_sef_audit_events_write_once;", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task AuditChain_FirstEventSequence1_ZeroPrev()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();

        await WriteAsync(api, Event(tenant, "first"));

        var first = Assert.Single(await ChainAsync(api, tenant));
        Assert.Equal(1, first.Sequence);
        Assert.Equal(Genesis, first.PrevHash);
        Assert.Matches("^[0-9a-f]{64}$", first.Hash);
        Assert.Equal(AuditChain.ComputeHash(first), first.Hash);
        var expected = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{Genesis}|{tenant:D}|1|{AuditKinds.CouponRetried}|{first.At:O}|||first")));
        Assert.Equal(expected, first.Hash);
        Assert.Equal((0, "OK"), await VerifyCliAsync(api, tenant));
    }

    [Fact]
    public async Task AuditChain_TwoConcurrentWriters_ContiguousSequence()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        await WriteAsync(api, Event(tenant, "seed"));
        using var start = new Barrier(2);

        async Task Writer(string name)
        {
            await Task.Yield();
            start.SignalAndWait();
            for (var i = 0; i < 15; i++)
            {
                await using var db = api.Database.CreateContext();
                if (i % 3 == 0)
                {
                    await using var tx = await db.Database.BeginTransactionAsync();
                    db.AuditEvents.Add(Event(tenant, $"{name}-{i}-a"));
                    db.AuditEvents.Add(Event(tenant, $"{name}-{i}-b"));
                    await db.SaveChangesAsync();
                    await tx.CommitAsync();
                }
                else
                {
                    db.AuditEvents.Add(Event(tenant, $"{name}-{i}"));
                    await db.SaveChangesAsync();
                }
            }
        }

        await Task.WhenAll(Task.Run(() => Writer("a")), Task.Run(() => Writer("b")));

        var chain = await ChainAsync(api, tenant);
        Assert.Equal(Enumerable.Range(1, 1 + 2 * 20).Select(i => (long)i), chain.Select(e => e.Sequence));
        for (var i = 1; i < chain.Count; i++) Assert.Equal(chain[i - 1].Hash, chain[i].PrevHash);
        await using (var db = api.Database.CreateContext()) Assert.Null(await AuditChain.VerifyAsync(db, tenant, CancellationToken.None));
    }

    [Fact]
    public async Task AuditChain_TamperedRow_VerifyReportsIt()
    {
        await using var api = await SefApi.CreateAsync();
        var edited = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var relinked = Guid.NewGuid();
        foreach (var tenant in new[] { edited, deleted, relinked })
        {
            for (var i = 1; i <= 3; i++) await WriteAsync(api, Event(tenant, $"event {i}"));
            Assert.Equal((0, "OK"), await VerifyCliAsync(api, tenant));
        }

        await TamperAsync(api, $"UPDATE sef.audit_events SET \"Detail\" = 'rewritten' WHERE \"TenantId\" = '{edited}' AND \"Sequence\" = 2");
        await TamperAsync(api, $"DELETE FROM sef.audit_events WHERE \"TenantId\" = '{deleted}' AND \"Sequence\" = 2");
        var chain = await ChainAsync(api, relinked);
        await TamperAsync(api, $"UPDATE sef.audit_events SET \"PrevHash\" = '{Genesis}' WHERE \"TenantId\" = '{relinked}' AND \"Sequence\" = 3");

        var editedResult = await VerifyCliAsync(api, edited);
        var deletedResult = await VerifyCliAsync(api, deleted);
        var relinkedResult = await VerifyCliAsync(api, relinked);

        Assert.Equal(1, editedResult.Code);
        Assert.Equal("Broken at sequence 2.", editedResult.Output);
        Assert.Equal((1, "Broken at sequence 2."), deletedResult);
        Assert.Equal((1, "Broken at sequence 3."), relinkedResult);
        Assert.NotEqual(Genesis, chain[2].PrevHash);
        Assert.NotEqual(0, (await VerifyCliAsync(api, Guid.Empty)).Code);
        await using var db = api.Database.CreateContext();
        Assert.Equal(2, await AuditChain.VerifyAsync(db, edited, CancellationToken.None));
    }

    [Fact]
    public async Task AuditChain_PerTenant()
    {
        await using var api = await SefApi.CreateAsync();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        await WriteAsync(api, Event(a, "a1"));
        await WriteAsync(api, Event(b, "b1"), Event(a, "a2"));
        await WriteAsync(api, Event(a, "a3"));

        var chainA = await ChainAsync(api, a);
        var chainB = await ChainAsync(api, b);
        Assert.Equal([1L, 2L, 3L], chainA.Select(e => e.Sequence));
        Assert.Equal(["a1", "a2", "a3"], chainA.Select(e => e.Detail));
        Assert.Equal([1L], chainB.Select(e => e.Sequence));
        Assert.Equal(Genesis, chainB[0].PrevHash);
        Assert.Equal(chainA[0].Hash, chainA[1].PrevHash);
        Assert.Equal((0, "OK"), await VerifyCliAsync(api, a));
        Assert.Equal((0, "OK"), await VerifyCliAsync(api, b));

        await using var connection = new NpgsqlConnection(api.Database.ConnectionString);
        await connection.OpenAsync();
        await using var duplicate = new NpgsqlCommand(
            $"INSERT INTO sef.audit_events (\"Id\", \"TenantId\", \"Kind\", \"At\", \"Sequence\", \"PrevHash\", \"Hash\") VALUES ('{Guid.NewGuid()}', '{a}', 'x', now(), 2, '', '')",
            connection);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => duplicate.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, ex.SqlState);
    }

    [Fact]
    public async Task AuditChain_AllExistingAuditKindsStillWritten()
    {
        var atk = new FakeAtkCa();
        await using var api = await SefApi.CreateAsync(atk: atk, services: s => s.AddSingleton(new SefAtkOptions { ApplicationId = 77 }));
        var tenant = Guid.NewGuid();

        var mintOutput = new StringWriter();
        Assert.Equal(0, await CredentialCli.RunAsync(["mint-credential", "--tenant", tenant.ToString(), "--expires-days", "7"],
            api.Database.ConnectionString, "Development", mintOutput, new StringWriter()));
        var token = Regex.Match(mintOutput.ToString(), "sef_[0-9a-f]{32}_[A-Za-z0-9_-]{43}").Value;
        var client = api.ClientWithToken(token);

        var created = await client.PostAsJsonAsync("/v1/registers",
            new CreateRegisterRequest(1, 1, 811234567, "FN-0001", "Prishtinë", CouponIds.CouponIdFor(1, 1, 5)), Json);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var registerId = (await created.Content.ReadFromJsonAsync<RegisterResponse>(Json))!.Id;

        using var key = FiscalPki.GenerateKey();
        await using (var db = api.Database.CreateContext())
        {
            (await db.Registers.SingleAsync(r => r.Id == registerId)).EncryptedPrivateKeyPem = api.Keys.Protect(key.ExportECPrivateKeyPem(), registerId);
            await db.SaveChangesAsync();
        }
        var request = new CertificateRequest("C=RKS, O=811234567, OU=1, L=1, CN=Market Co", key, HashAlgorithmName.SHA256);
        using (var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2)))
        {
            var uploaded = await client.PutAsJsonAsync($"/v1/registers/{registerId}/certificate",
                new UploadCertificateRequest(certificate.ExportCertificatePem()), Json);
            Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        }

        var unreadable = new Sef.Core.Keys.AesGcmKeyStore(new Dictionary<string, byte[]> { ["dev"] = RandomNumberGenerator.GetBytes(32) }, "dev", "SEF_KEY");
        await using (var db = api.Database.CreateContext())
        {
            (await db.Registers.SingleAsync(r => r.Id == registerId)).EncryptedPrivateKeyPem = unreadable.Protect(key.ExportECPrivateKeyPem(), registerId);
            await db.SaveChangesAsync();
        }
        var onboarded = await client.PostAsJsonAsync($"/v1/registers/{registerId}/onboard", new OnboardRegisterRequest("123456", "Market Co", true), Json);
        Assert.Equal(HttpStatusCode.OK, onboarded.StatusCode);

        SefRegister register;
        await using (var db = api.Database.CreateContext()) register = await db.Registers.AsNoTracking().SingleAsync(r => r.Id == registerId);
        var coupon = await api.AddCouponAsync(register, DateTime.UtcNow.AddMinutes(-5), null, Sef.Core.Store.CouponState.Rejected);
        atk.Respond = () => FakeAtkCa.Json(HttpStatusCode.ServiceUnavailable, "{}");
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/v1/coupons/{coupon.Id}/retry", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/coupons/rejected")).StatusCode);

        Assert.True(CredentialTokens.TryParseId(token, out var credentialId));
        Assert.Equal(0, await CredentialCli.RunAsync(["revoke-credential", "--id", credentialId.ToString()],
            api.Database.ConnectionString, "Development", new StringWriter(), new StringWriter()));

        var chain = await ChainAsync(api, tenant);
        Assert.Equal(
            [
                AuditKinds.CredentialMinted, AuditKinds.RegisterCreated, AuditKinds.NumberingFloorSet, AuditKinds.CertificateUploaded,
                AuditKinds.OnboardKeyReplaced, AuditKinds.RegisterOnboarded, AuditKinds.CouponRetried, AuditKinds.RejectedQueueViewed,
                AuditKinds.CredentialRevoked,
            ],
            chain.Select(e => e.Kind));
        Assert.Equal(Enumerable.Range(1, chain.Count).Select(i => (long)i), chain.Select(e => e.Sequence));
        Assert.Contains("expires", chain[0].Detail);
        Assert.All(chain, e => Assert.Equal(AuditChain.ComputeHash(e), e.Hash));
        Assert.Equal((0, "OK"), await VerifyCliAsync(api, tenant));
    }
    [Fact]
    public async Task AuditChain_LocalTimeInput_SameHashOnVerify()
    {
        await using var api = await SefApi.CreateAsync();
        var tenant = Guid.NewGuid();
        var utc = new DateTime(2026, 12, 8, 23, 30, 0, DateTimeKind.Utc).AddTicks(1234567);
        var local = Event(tenant, "local");
        local.At = utc.ToLocalTime();
        var unspecified = Event(tenant, "unspecified");
        unspecified.At = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);

        await WriteAsync(api, local, unspecified);

        var chain = await ChainAsync(api, tenant);
        var expected = new DateTime(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc);
        Assert.All(chain, e => Assert.Equal(expected, e.At));
        Assert.All(chain, e => Assert.Equal(AuditChain.ComputeHash(e), e.Hash));
        Assert.Equal((0, "OK"), await VerifyCliAsync(api, tenant));
    }
}
