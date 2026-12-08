using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Sef.Core.Atk;
using Sef.Core.Keys;
using Sef.Core.Store;
using Sef.Hosting;
using Sef.Local.Auth;
using Sef.Local.Data;

namespace Sef.Local;

public sealed class LocalProgram
{
    public static async Task<int> Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var environment = builder.Environment;

        var startup = LocalStartupResult.Validate(builder.Configuration, requireUrls: !environment.IsEnvironment("Testing"));
        if (startup.Options is not { } local || startup.Lock is not { } instanceLock)
        {
            await Console.Error.WriteLineAsync(startup.Message);
            return startup.ExitCode;
        }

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

        builder.Services.AddSingleton(instanceLock);
        builder.Services.AddSingleton(local);
        builder.Services.AddDbContext<LocalDbContext>(options => options.UseSqlite(LocalDbContext.ConnectionString(local.DataDirectory)));
        builder.Services.AddScoped<SefStoreContext>(sp => sp.GetRequiredService<LocalDbContext>());
        builder.Services.AddHostedService<LocalMigrationService>();
        builder.Services.AddSefV1Controllers();
        builder.Services.AddOpenApi();

        builder.Services.AddSingleton<IKeyStore>(keyStore);
        var atkOptions = SefAtkOptions.From(builder.Configuration, environment.IsProduction());
        builder.Services.AddSefEngine(builder.Configuration, atkOptions, out _);
        builder.Services.AddAuthentication(LocalTokenAuthenticationHandler.Scheme)
            .AddScheme<AuthenticationSchemeOptions, LocalTokenAuthenticationHandler>(LocalTokenAuthenticationHandler.Scheme, null);
        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder(LocalTokenAuthenticationHandler.Scheme).RequireAuthenticatedUser().Build())
            .AddPolicy(SefPolicies.TenantWide, p => p.AddAuthenticationSchemes(LocalTokenAuthenticationHandler.Scheme).RequireAuthenticatedUser()
                .RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == SefClaims.Register)));

        var app = builder.Build();

        app.UseMiddleware<ProblemMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<UnboundMiddleware>();
        app.MapOpenApi().AllowAnonymous();
        app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous().ExcludeFromDescription();
        app.MapControllers();

        await app.RunAsync();
        return 0;
    }
}
