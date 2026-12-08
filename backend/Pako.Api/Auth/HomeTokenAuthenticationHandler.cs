using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Pako.Api.Services.Sync;
using Pako.Infrastructure;

namespace Pako.Api.Auth;

public class HomeTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    PakoDbContext db,
    IStringLocalizer<ErrorMessages> localizer)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "HomeToken";
    public const string Policy = "SyncHome";
    public const string HomeIdClaim = "home_id";
    public const string CompanyIdClaim = "company_id";
    private const string Revoked = "SyncHomeRevoked";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var token = header["Bearer ".Length..].Trim();
        if (!HomeTokens.IsWellFormed(token)) return AuthenticateResult.NoResult();

        var id = HomeTokens.CredentialId(token);
        var credential = await db.SyncHomeCredentials.AsNoTracking()
            .Where(c => c.Id == id)
            .Select(c => new
            {
                c.HomeId,
                c.CompanyId,
                c.TokenHash,
                c.RevokedAt,
                HomeRevokedAt = db.SyncHomes.Where(h => h.Id == c.HomeId).Select(h => h.RevokedAt).FirstOrDefault()
            })
            .FirstOrDefaultAsync(Context.RequestAborted);
        if (credential is null || !HomeTokens.Matches(token, credential.TokenHash)) return AuthenticateResult.Fail("Invalid home token.");
        if (credential.RevokedAt is not null || credential.HomeRevokedAt is not null) return AuthenticateResult.Fail(Revoked);

        var identity = new ClaimsIdentity(
            [new Claim(HomeIdClaim, credential.HomeId.ToString()), new Claim(CompanyIdClaim, credential.CompanyId.ToString())],
            SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var result = await HandleAuthenticateOnceSafeAsync();
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        if (result.Failure?.Message != Revoked) return;
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status401Unauthorized,
            Title = localizer[Revoked].Value,
            Instance = Request.Path
        };
        problem.Extensions["code"] = Revoked;
        await Response.WriteAsJsonAsync(problem, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json", Context.RequestAborted);
    }
}
