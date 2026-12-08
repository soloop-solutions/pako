using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sef.Cloud.Data;
using Sef.Contracts;
using Sef.Core.Store;

namespace Sef.Cloud.Auth;

public static class SefClaims
{
    public const string Tenant = "sef:tenant";
    public const string Register = "sef:register";
    public const string Credential = "sef:credential";
}

public static class SefPolicies
{
    public const string TenantWide = "SefTenantWide";
}

public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    SefDbContext db,
    TimeProvider clock,
    FailedAuthLimiter limiter) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Scheme = "SefApiKey";
    private const string BearerPrefix = "Bearer ";
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LastUsedWriteTimeout = TimeSpan.FromSeconds(2);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(header)) return AuthenticateResult.NoResult();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)) return Invalid();

        var token = header[BearerPrefix.Length..].Trim();
        SefApiCredential? credential = null;
        if (CredentialTokens.TryParseId(token, out var id))
        {
            credential = await db.ApiCredentials.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, Context.RequestAborted);
        }
        var matches = CredentialTokens.Verify(token, credential?.KeyHash);
        var now = clock.GetUtcNow().UtcDateTime;
        if (credential is null || !matches || credential.RevokedAt is not null || credential.ExpiresAt <= now) return Invalid();
        if (credential.LastUsedAt is null || credential.LastUsedAt < now - LastUsedResolution) await TouchAsync(credential.Id, now);

        var claims = new List<Claim>
        {
            new(SefClaims.Tenant, credential.TenantId.ToString("D")),
            new(SefClaims.Credential, credential.Id.ToString("D")),
        };
        if (credential.RegisterId is { } registerId) claims.Add(new Claim(SefClaims.Register, registerId.ToString("D")));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)), Scheme));
    }

    private async Task TouchAsync(Guid credentialId, DateTime now)
    {
        var stale = now - LastUsedResolution;
        using var timeout = new CancellationTokenSource(LastUsedWriteTimeout);
        try
        {
            await db.ApiCredentials
                .Where(c => c.Id == credentialId && (c.LastUsedAt == null || c.LastUsedAt < stale))
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.LastUsedAt, now), timeout.Token);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not record the last use of credential {CredentialId}", credentialId);
        }
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var client = FailedAuthLimiter.KeyFor(Context.Connection.RemoteIpAddress);
        if (!limiter.TryRecordFailure(client, out var retryAfter))
        {
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await Response.WriteAsJsonAsync(new ProblemResponse(ProblemCodes.RateLimited, "Too many failed authentication attempts. Try again later."));
            return;
        }
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        await Response.WriteAsJsonAsync(new ProblemResponse(ProblemCodes.Unauthorized, "A valid API credential is required."));
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await Response.WriteAsJsonAsync(new ProblemResponse(ProblemCodes.Forbidden, "The credential is limited to one register and cannot do this."));
    }

    private static AuthenticateResult Invalid() => AuthenticateResult.Fail("The API credential is not valid.");
}
