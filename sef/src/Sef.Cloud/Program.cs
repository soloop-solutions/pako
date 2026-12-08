using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Sef.Cloud.Auth;
using Sef.Cloud.Data;
using Sef.Core.Atk;
using Sef.Core.Keys;
using Sef.Core.Store;
using Sef.Hosting;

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
builder.Services.AddScoped<SefStoreContext>(sp => sp.GetRequiredService<SefDbContext>());
builder.Services.AddSefV1Controllers();
builder.Services.AddOpenApi();

builder.Services.AddSingleton<FailedAuthLimiter>();
builder.Services.AddSingleton<IKeyStore>(keyStore);
var atkOptions = SefAtkOptions.From(builder.Configuration, builder.Environment.IsProduction());
builder.Services.AddSefEngine(builder.Configuration, atkOptions, out _);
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
