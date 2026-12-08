using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sef.Cloud;
using Sef.Cloud.Auth;
using Sef.Cloud.Data;
using Sef.Cloud.Services;
using Sef.Contracts;
using Sef.Core.Keys;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Issuing;

if (CredentialCli.IsCommand(args))
{
    var cli = WebApplication.CreateBuilder(new WebApplicationOptions());
    return await CredentialCli.RunAsync(args, cli.Configuration.GetConnectionString("Sef"), cli.Environment.EnvironmentName, Console.Out, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);
var environment = builder.Environment;
var allowDevKey = builder.Configuration.GetValue("Sef:AllowDevKey", false);
if (allowDevKey && !environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
{
    throw new InvalidOperationException("Sef:AllowDevKey is only allowed in Development and Testing.");
}
var keyStore = AesGcmKeyStore.From(builder.Configuration, allowDevFallback: environment.IsDevelopment() || allowDevKey, envPrefix: "SEF_KEY");
if (!keyStore.HasKey && !environment.IsDevelopment())
{
    throw new InvalidOperationException("SEF_KEY (or SEF_KEY_<ID> with SEF_KEY_ACTIVE) is required outside Development.");
}
if (environment.IsProduction() && string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Sef")))
{
    throw new InvalidOperationException("ConnectionStrings:Sef is required in Production.");
}

builder.Services.AddDbContext<SefDbContext>((sp, options) =>
    options.UseNpgsql(sp.GetRequiredService<IConfiguration>().GetConnectionString("Sef")));
builder.Services.AddControllers();
builder.Services.Configure<ApiBehaviorOptions>(o => o.InvalidModelStateResponseFactory = context =>
{
    var first = context.ModelState.Where(e => e.Value?.Errors.Count > 0)
        .Select(e => $"{e.Key}: {e.Value!.Errors[0].ErrorMessage}").FirstOrDefault();
    return new BadRequestObjectResult(new ProblemResponse(ProblemCodes.Validation, first ?? "The request is invalid."));
});
builder.Services.AddOpenApi();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<FailedAuthLimiter>();
builder.Services.AddSingleton<IKeyStore>(keyStore);
builder.Services.AddScoped<IFiscalNumbering, SefNumbering>();
builder.Services.AddScoped(sp => new CouponIssuer(sp.GetRequiredService<IFiscalNumbering>(),
    sp.GetRequiredService<IConfiguration>().GetValue("Sef:SignatureEncoding", SignatureEncoding.Der)));
builder.Services.AddScoped<RegisterStore>();
builder.Services.AddScoped<CouponService>();

var atkOptions = SefAtkOptions.From(builder.Configuration, builder.Environment.IsProduction());
builder.Services.AddSingleton(atkOptions);
builder.Services.AddHttpClient<AtkFiscalClient>(client =>
{
    client.BaseAddress = atkOptions.BaseUrl;
    client.Timeout = SefAtkOptions.Timeout;
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    AllowAutoRedirect = false,
    SslOptions = new System.Net.Security.SslClientAuthenticationOptions
    {
        EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
    },
});
builder.Services.AddScoped<CouponDispatcher>();
builder.Services.AddScoped<OnboardingService>();
builder.Services.AddSingleton<CouponSendJob>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CouponSendJob>());
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<HttpTenantAccessor>();
builder.Services.AddScoped<ITenantAccessor>(sp => sp.GetRequiredService<HttpTenantAccessor>());
builder.Services.AddScoped<ICredentialScope>(sp => sp.GetRequiredService<HttpTenantAccessor>());
builder.Services.AddAuthentication(ApiKeyAuthenticationHandler.Scheme)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.Scheme, null);
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder(ApiKeyAuthenticationHandler.Scheme).RequireAuthenticatedUser().Build())
    .AddPolicy(SefPolicies.TenantWide, p => p.AddAuthenticationSchemes(ApiKeyAuthenticationHandler.Scheme).RequireAuthenticatedUser()
        .RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == SefClaims.Register)));

var app = builder.Build();

app.UseMiddleware<ProblemMiddleware>();
app.UseAuthentication();
app.UseAuthorization();
app.MapOpenApi().AllowAnonymous();
app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous().ExcludeFromDescription();
app.MapControllers();

await app.RunAsync();
return 0;

public partial class Program;
