using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sef.Contracts;
using Sef.Hosting;
using Sef.Local.Data;

namespace Sef.Local.Auth;

public sealed class LocalTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    LocalOptions local,
    LocalDbContext db) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Scheme = "SefLocalToken";
    private const string BearerPrefix = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(header)) return AuthenticateResult.NoResult();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.Fail("The token is not valid.");

        if (!local.Matches(header[BearerPrefix.Length..].Trim())) return AuthenticateResult.Fail("The token is not valid.");

        var tenantId = await db.Settings.AsNoTracking().Select(s => s.TenantId).SingleAsync(Context.RequestAborted);
        var claims = new List<Claim> { new(SefClaims.Credential, local.CredentialId.ToString("D")) };
        if (tenantId is { } tenant) claims.Add(new Claim(SefClaims.Tenant, tenant.ToString("D")));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)), Scheme));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        await Response.WriteAsJsonAsync(new ProblemResponse(ProblemCodes.Unauthorized, "A valid API credential is required."));
    }
}
