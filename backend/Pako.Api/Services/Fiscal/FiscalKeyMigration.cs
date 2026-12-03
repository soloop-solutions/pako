using Microsoft.EntityFrameworkCore;
using Pako.Infrastructure;

namespace Pako.Api.Services.Fiscal;

public static class FiscalKeyMigration
{
    public static async Task<int> RunAsync(PakoDbContext db, IFiscalKeyProtector protector, ILogger logger, CancellationToken cancellationToken = default)
    {
        var legacy = await db.PosRegisters
            .Where(r => r.EncryptedPrivateKeyPem != null && !r.EncryptedPrivateKeyPem.StartsWith(FiscalKeyProtector.Format + "."))
            .ToListAsync(cancellationToken);
        if (legacy.Count == 0) return 0;

        foreach (var register in legacy)
        {
            var plain = register.EncryptedPrivateKeyPem!;
            var protectedKey = protector.Protect(plain, register.Id);
            if (protector.Unprotect(protectedKey, register.Id) != plain) throw new InvalidOperationException("Fiscal key round-trip failed; nothing was changed.");
            register.EncryptedPrivateKeyPem = protectedKey;
        }
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Encrypted {Count} legacy fiscal private key(s) at rest", legacy.Count);
        return legacy.Count;
    }
}
