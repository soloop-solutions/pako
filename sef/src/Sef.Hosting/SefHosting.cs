using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sef.Core.Signing;
using Sef.Contracts;
using Sef.Core;
using Sef.Core.Atk;
using Sef.Core.Issuing;
using Sef.Core.Onboarding;
using Sef.Core.Sending;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Issuing;

namespace Sef.Hosting;

public static class SefHosting
{
    public static IServiceCollection AddSefEngine(this IServiceCollection s, IConfiguration config, SefAtkOptions atk, out IHttpClientBuilder atkClient)
    {
        s.AddSingleton(TimeProvider.System);
        s.AddScoped<IFiscalNumbering, SefNumbering>();
        s.AddScoped(sp => new CouponIssuer(sp.GetRequiredService<IFiscalNumbering>(),
            config.GetValue("Sef:SignatureEncoding", SignatureEncoding.Der)));
        s.AddScoped<RegisterStore>();
        s.AddScoped<CouponService>();

        s.AddSingleton(atk);
        atkClient = s.AddHttpClient<AtkFiscalClient>(client =>
        {
            client.BaseAddress = atk.BaseUrl;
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
        s.AddScoped<CouponDispatcher>();
        s.AddScoped<OnboardingService>();
        s.TryAddSingleton<ISigningGuard, NoSigningGuard>();
        s.AddSingleton<DeadlineWatchJob>();
        s.AddHostedService(sp => sp.GetRequiredService<DeadlineWatchJob>());
        s.AddSingleton<CouponSendJob>();
        s.AddHostedService(sp => sp.GetRequiredService<CouponSendJob>());
        return s;
    }

    public static IMvcBuilder AddSefV1Controllers(this IServiceCollection s)
    {
        var mvc = s.AddControllers().AddApplicationPart(typeof(SefHosting).Assembly);
        s.Configure<ApiBehaviorOptions>(o => o.InvalidModelStateResponseFactory = context =>
        {
            var first = context.ModelState.Where(e => e.Value?.Errors.Count > 0)
                .Select(e => $"{e.Key}: {e.Value!.Errors[0].ErrorMessage}").FirstOrDefault();
            return new BadRequestObjectResult(new ProblemResponse(ProblemCodes.Validation, first ?? "The request is invalid."));
        });
        s.AddTransient<IStartupFilter, ModelMetadataWarmup>();
        s.AddHttpContextAccessor();
        s.AddScoped<HttpTenantAccessor>();
        s.AddScoped<ITenantAccessor>(sp => sp.GetRequiredService<HttpTenantAccessor>());
        s.AddScoped<ICredentialScope>(sp => sp.GetRequiredService<HttpTenantAccessor>());
        return mvc;
    }
}
