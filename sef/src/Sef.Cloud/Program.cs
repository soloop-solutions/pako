using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sef.Cloud;
using Sef.Cloud.Data;
using Sef.Cloud.Services;
using Sef.Contracts;
using Sef.Core.Keys;
using Sef.Fiscal.Xk;
using Sef.Fiscal.Xk.Issuing;

var builder = WebApplication.CreateBuilder(args);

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
builder.Services.AddSingleton<IKeyStore>(sp =>
{
    var environment = sp.GetRequiredService<IHostEnvironment>();
    return AesGcmKeyStore.From(sp.GetRequiredService<IConfiguration>(),
        allowDevFallback: environment.IsDevelopment() || environment.IsEnvironment("Testing"), envPrefix: "SEF_KEY");
});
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
builder.Services.AddSingleton<ITenantAccessor, DenyAllTenantAccessor>();

var app = builder.Build();

app.UseMiddleware<ProblemMiddleware>();
app.MapOpenApi();
app.MapControllers();

app.Run();

public partial class Program;
