using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Sef.Core.Atk;
using Sef.Core.Keys;
using Sef.Core.Signing;
using Sef.Core.Store;
using Sef.Hosting;
using Sef.Local.Auth;
using Sef.Local.Data;

namespace Sef.Local;

public sealed class LocalProgram
{
    public static async Task<int> Main(string[] args)
    {
        if (LocalCli.IsCommand(args)) return await LocalCli.RunAsync(args, Console.Out, Console.Error);

        LocalThreadPool.EnsureMinimum();
        var builder = WebApplication.CreateBuilder(args);
        var environment = builder.Environment;

        var allowPortZero = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var startup = LocalStartupResult.Validate(builder.Configuration, allowPortZero);
        if (startup.Options is not { } local || startup.Lock is not { } instanceLock)
        {
            await Console.Error.WriteLineAsync(startup.Message);
            return startup.ExitCode;
        }

        if (await SchemaGuard.CheckAsync(local.DataDirectory, CancellationToken.None) is { } newerSchema)
        {
            instanceLock.Dispose();
            await Console.Error.WriteLineAsync(newerSchema);
            return SchemaGuard.ExitNewerSchema;
        }

        SefAtkOptions atkOptions;
        AesGcmKeyStore keyStore;
        try
        {
            var allowDevKey = builder.Configuration.GetValue("Sef:AllowDevKey", false);
            if (allowDevKey && !environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
            {
                throw new InvalidOperationException("Sef:AllowDevKey is only allowed in Development and Testing.");
            }
            keyStore = AesGcmKeyStore.From(builder.Configuration, allowDevFallback: environment.IsDevelopment() || allowDevKey, envPrefix: "SEF_KEY");
            if (!keyStore.HasKey && !environment.IsDevelopment())
            {
                throw new InvalidOperationException("SEF_KEY (or SEF_KEY_<ID> with SEF_KEY_ACTIVE) is required outside Development.");
            }
            atkOptions = SefAtkOptions.From(builder.Configuration, environment.IsProduction());
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or CryptographicException)
        {
            instanceLock.Dispose();
            await Console.Error.WriteLineAsync(ex.Message.ReplaceLineEndings(" "));
            return LocalOptions.ExitUsage;
        }

        var ports = builder.Configuration["urls"]!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(u => new Uri(u).Port).Distinct().ToList();
        builder.WebHost.ConfigureKestrel(o =>
        {
            foreach (var port in ports) o.Listen(IPAddress.Loopback, port);
        });

        builder.Services.AddSingleton(instanceLock);
        builder.Services.AddHostedService<InstanceLockRelease>();
        builder.Services.AddSingleton(local);
        builder.Services.AddDbContext<LocalDbContext>(options => options.UseSqlite(LocalDbContext.ConnectionString(local.DataDirectory)));
        builder.Services.AddScoped<SefStoreContext>(sp => sp.GetRequiredService<LocalDbContext>());
        builder.Services.AddHostedService<LocalMigrationService>();
        builder.Services.AddSefV1Controllers();
        builder.Services.AddOpenApi();

        builder.Services.AddSingleton<IKeyStore>(keyStore);
        builder.Services.AddSingleton<IMonotonicClock, TickCountClock>();
        builder.Services.AddSingleton(new ClockGuardOptions());
        builder.Services.AddSingleton<IClockFloor, LocalClockFloor>();
        builder.Services.AddSingleton<ClockGuard>();
        builder.Services.AddSingleton<ISigningGuard, LocalSigningGuard>();
        builder.Services.AddSefEngine(builder.Configuration, atkOptions, out var atkClient);
        atkClient.AddHttpMessageHandler(sp => new AtkDateObserver(sp.GetRequiredService<ClockGuard>()));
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
        app.UseMiddleware<ClockAuditMiddleware>();
        app.MapOpenApi().AllowAnonymous();
        app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous().ExcludeFromDescription();
        app.MapControllers();

        var exitCode = 0;
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
            if (addresses.Any(a => !LocalOptions.IsLoopbackUrls(a, allowPortZero)))
            {
                exitCode = LocalOptions.ExitUsage;
                Console.Error.WriteLine("Sef.Local is listening on a non-loopback address; stopping.");
                app.Lifetime.StopApplication();
            }
        });

        await app.RunAsync();
        return exitCode;
    }
}
