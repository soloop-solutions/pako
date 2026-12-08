using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Data;

namespace Sef.Cloud.Auth;

public static class CredentialCli
{
    private const string Mint = "mint-credential";
    private const string Revoke = "revoke-credential";
    private const string Usage =
        "Usage: dotnet run --project sef/src/Sef.Cloud -- mint-credential --tenant <guid> [--register <guid>] [--allow-production]\n" +
        "       dotnet run --project sef/src/Sef.Cloud -- revoke-credential --id <guid> [--allow-production]";

    public static bool IsCommand(string[] args) => args.Length > 0 && args[0] is Mint or Revoke;

    public static async Task<int> RunAsync(string[] args, string? connectionString, string environmentName, TextWriter output, TextWriter error)
    {
        if (!IsCommand(args) || !TryParse(args[1..], out var values, out var allowProduction))
        {
            await error.WriteLineAsync(Usage);
            return 2;
        }
        if (!environmentName.Equals(Environments.Development, StringComparison.OrdinalIgnoreCase) && !allowProduction)
        {
            await error.WriteLineAsync($"Refusing to change credentials in the '{environmentName}' environment. Pass --allow-production to confirm.");
            return 3;
        }
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await error.WriteLineAsync("ConnectionStrings:Sef is not configured.");
            return 2;
        }

        await using var db = new SefDbContext(new DbContextOptionsBuilder<SefDbContext>().UseNpgsql(connectionString).Options);
        var now = DateTime.UtcNow;
        if (args[0] == Mint)
        {
            if (!TryGuid(values, "--tenant", out var tenantId) || !TryOptionalGuid(values, "--register", out var registerId) || values.ContainsKey("--id"))
            {
                await error.WriteLineAsync(Usage);
                return 2;
            }
            if (registerId is not null && !await db.Registers.AnyAsync(r => r.TenantId == tenantId && r.Id == registerId))
            {
                await error.WriteLineAsync($"Register {registerId} does not belong to tenant {tenantId}.");
                return 1;
            }
            var (credential, token) = CredentialTokens.Create(tenantId, registerId, now);
            db.ApiCredentials.Add(credential);
            db.AuditEvents.Add(Event(AuditKinds.CredentialMinted, credential, now,
                registerId is null ? "Tenant-wide credential minted." : "Register-scoped credential minted."));
            await db.SaveChangesAsync();
            await output.WriteLineAsync($"Credential {credential.Id} for tenant {tenantId}{(registerId is null ? string.Empty : $", register {registerId}")}.");
            await output.WriteLineAsync("Token, shown once (only its hash is stored):");
            await output.WriteLineAsync(token);
            return 0;
        }

        if (!TryGuid(values, "--id", out var id) || values.Count != 1)
        {
            await error.WriteLineAsync(Usage);
            return 2;
        }
        var row = await db.ApiCredentials.SingleOrDefaultAsync(c => c.Id == id);
        if (row is null)
        {
            await error.WriteLineAsync($"Credential {id} does not exist.");
            return 1;
        }
        if (row.RevokedAt is not null)
        {
            await output.WriteLineAsync($"Credential {id} was already revoked at {row.RevokedAt:O}.");
            return 0;
        }
        row.RevokedAt = now;
        db.AuditEvents.Add(Event(AuditKinds.CredentialRevoked, row, now, "Credential revoked."));
        await db.SaveChangesAsync();
        await output.WriteLineAsync($"Credential {id} revoked.");
        return 0;
    }

    private static SefAuditEvent Event(string kind, SefApiCredential credential, DateTime now, string detail) => new()
    {
        Id = Guid.NewGuid(), TenantId = credential.TenantId, CredentialId = credential.Id, Kind = kind, RegisterId = credential.RegisterId,
        At = now, Detail = detail,
    };

    private static bool TryParse(string[] args, out Dictionary<string, string> values, out bool allowProduction)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        allowProduction = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--allow-production":
                    allowProduction = true;
                    break;
                case "--tenant" or "--register" or "--id" when i + 1 < args.Length && !values.ContainsKey(args[i]):
                    values[args[i]] = args[++i];
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool TryGuid(Dictionary<string, string> values, string name, out Guid value)
    {
        value = Guid.Empty;
        return values.TryGetValue(name, out var raw) && Guid.TryParse(raw, out value) && value != Guid.Empty;
    }

    private static bool TryOptionalGuid(Dictionary<string, string> values, string name, out Guid? value)
    {
        value = null;
        if (!values.ContainsKey(name)) return true;
        if (!TryGuid(values, name, out var parsed)) return false;
        value = parsed;
        return true;
    }
}
