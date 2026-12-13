using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.DataProtection;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.IdentityModel.Tokens;
using Microsoft.EntityFrameworkCore;
using Pako.Api.Auth;
using Pako.Api.Middleware;
using Pako.Infrastructure;
using Pako.Infrastructure.Identity;

var builder = WebApplication.CreateBuilder(args);

// Machine-only secrets (e.g. the Resend key, docs/EMAIL.md): appsettings.{Environment}.local.json is
// gitignored. Inserted before environment variables, so a server's env still wins.
{
    var sources = builder.Configuration.Sources;
    // The unprefixed env source comes after appsettings.{Env}.json; the ASPNETCORE_/DOTNET_ ones come
    // before appsettings.json, and inserting there would let appsettings.json override this file.
    var envIndex = sources.ToList().FindLastIndex(s =>
        s is Microsoft.Extensions.Configuration.EnvironmentVariables.EnvironmentVariablesConfigurationSource { Prefix: null or "" });
    var local = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
    {
        Path = $"appsettings.{builder.Environment.EnvironmentName}.local.json",
        Optional = true,
        ReloadOnChange = true,
    };
    local.ResolveFileProvider();
    if (local.FileProvider is null) local.FileProvider = builder.Environment.ContentRootFileProvider;
    if (envIndex < 0) sources.Add(local); else sources.Insert(envIndex, local);
}

// Add services to the container.

builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
var desktop = builder.Configuration.GetSection(Pako.Api.Desktop.DesktopOptions.Section).Get<Pako.Api.Desktop.DesktopOptions>()
    ?? new Pako.Api.Desktop.DesktopOptions();
builder.Services.AddSingleton(desktop);
var uploads = Pako.Api.Services.UploadStorage.From(desktop);
builder.Services.AddSingleton(uploads);
var syncOptions = Pako.Api.Sync.SyncOptions.From(builder.Configuration, desktop);
builder.Services.AddControllers(options =>
    {
        options.Filters.Add<Pako.Api.Authorization.ActiveUserFilter>();
        options.Filters.Add<Pako.Api.Services.ExportNumberStyleFilter>();
        if (desktop.Enabled) options.Filters.Add<Pako.Api.Desktop.LicenseEnforcementFilter>();
        if (syncOptions.Paired) options.Filters.Add<Pako.Api.Sync.CloudOwnedMasterDataFilter>();
    })
    .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new Pako.Api.Controllers.DesktopControllerFeatureProvider(desktop.Enabled)));
if (desktop.Enabled)
{
    builder.Services.TryAddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<Pako.Api.Desktop.IMachineIdProvider, Pako.Api.Desktop.WindowsMachineIdProvider>();
    builder.Services.AddSingleton(new Pako.Api.Desktop.LicensePublicKeyHolder(Pako.Domain.Desktop.LicensePublicKey.Value.ToArray()));
    builder.Services.AddScoped<Pako.Api.Desktop.DesktopLicenseService>();
    builder.Services.AddSingleton<Pako.Api.Desktop.RecoveryThrottle>();
}
builder.Services.Configure<Pako.Api.Auth.PlatformOptions>(builder.Configuration.GetSection(Pako.Api.Auth.PlatformOptions.Section));
builder.Services.AddAuthRateLimit(builder.Configuration.GetValue("Platform:AuthRequestsPerMinute", 30));
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi(options => options.AddDocumentTransformer<Pako.Api.Services.FormFileSchemaTransformer>());
builder.Services.AddPakoInfrastructure(builder.Configuration);
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

const string CorsPolicy = "CorsPolicy";
builder.Services.AddCors(options =>
{
    options.AddPolicy(CorsPolicy, policy =>
        policy.WithOrigins(
                "http://localhost:5173",
                "http://localhost:5180",
                "http://localhost:5181",
                "http://127.0.0.1:5173",
                "http://127.0.0.1:5180",
                "http://127.0.0.1:5181",
                "http://localhost:5174",
                "http://127.0.0.1:5174",
                "https://pakoerp.netlify.app")
            // Extra origins from config (Cors:ExtraOrigins), e.g. the dev web app on the shop LAN
            // so a till tablet can open it: http://192.168.0.21:5174.
            .WithOrigins(builder.Configuration.GetSection("Cors:ExtraOrigins").Get<string[]>() ?? [])
            .AllowAnyHeader()
            .AllowAnyMethod());
});

// Identity's password-reset tokens are data-protected. Keys default to the machine's user profile;
// a multi-instance deployment must persist them in one shared place (docs/USER_ACCESS_PLAN.md §5).
builder.Services.AddDataProtection().SetApplicationName("Pako");

builder.Services.AddIdentityCore<AppUser>(options =>
    {
        // docs/USER_ACCESS_PLAN.md §5.
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Lockout.AllowedForNewUsers = true;
        options.User.RequireUniqueEmail = true;

        // CFA-047: enforce strong passwords.
        options.Password.RequiredLength = 10;
        options.Password.RequireDigit = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireNonAlphanumeric = true;
    })
    .AddEntityFrameworkStores<PakoDbContext>()
    .AddDefaultTokenProviders();

var jwtSection = builder.Configuration.GetSection("Jwt");
var jwtKey = jwtSection["Key"]
    ?? throw new InvalidOperationException("Missing Jwt:Key. Set it in appsettings, or the Jwt__Key environment variable.");
var jwtIssuer = jwtSection["Issuer"] ?? "Pako";
var jwtAudience = jwtSection["Audience"] ?? "Pako";
var jwtExpiryMinutes = int.TryParse(jwtSection["ExpiryMinutes"], out var minutes) ? minutes : 15;
var refreshDays = int.TryParse(jwtSection["RefreshTokenDays"], out var rd) ? rd : 30;
var refreshGraceSeconds = int.TryParse(jwtSection["RefreshReuseGraceSeconds"], out var rg) ? rg : 30;

builder.Services.AddSingleton(new JwtOptions
{
    Key = jwtKey,
    Issuer = jwtIssuer,
    Audience = jwtAudience,
    ExpiryMinutes = jwtExpiryMinutes,
    RefreshTokenDays = refreshDays,
    RefreshReuseGraceSeconds = refreshGraceSeconds
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Pako.Infrastructure.Audit.IAuditContext, Pako.Api.Services.HttpAuditContext>();
builder.Services.AddScoped<IJwtTokenService, JwtTokenService>();
builder.Services.AddScoped<RefreshTokenService>();
builder.Services.AddScoped<Pako.Api.Services.NumberSeriesService>();
builder.Services.AddScoped<Pako.Api.Authorization.CompanyAccessContext>();
builder.Services.AddScoped<Pako.Api.Authorization.PortalContext>();
builder.Services.AddScoped<Pako.Api.Services.PayrollRunComposer>();
builder.Services.AddScoped<Pako.Api.Services.LedgerAggregator>();
builder.Services.AddScoped<Pako.Api.Services.ExportLabels>();
builder.Services.AddScoped<Pako.Api.Services.BankStatementService>();
builder.Services.AddScoped<Pako.Api.Services.TaxReportService>();
builder.Services.AddScoped<Pako.Api.Services.ReportSourceResolver>();
builder.Services.AddScoped<Pako.Api.Services.VendorLedgerService>();
builder.Services.AddSingleton<Pako.Api.Services.ActionTokenService>();
builder.Services.AddScoped<Pako.Api.Services.PayrollParameterProvider>();
builder.Services.AddScoped<Pako.Api.Services.PayslipDocumentService>();
builder.Services.AddScoped<Pako.Api.Services.LeaveService>();
builder.Services.AddScoped<Pako.Api.Services.EmployeeLoanService>();
builder.Services.AddScoped<Pako.Api.Services.CommissionService>();
builder.Services.AddScoped<Pako.Api.Services.ExpenseClaimService>();
builder.Services.AddScoped<Pako.Api.Services.FirmPayrollService>();
builder.Services.AddScoped<Pako.Api.Services.TimesheetService>();
builder.Services.AddScoped<Pako.Api.Services.PartnerStatementService>();
builder.Services.AddScoped<Pako.Api.Services.UserAdminService>();
builder.Services.AddScoped<Pako.Api.Services.DashboardService>();
builder.Services.AddScoped<Pako.Api.Services.StockService>();
builder.Services.AddScoped<Pako.Api.Services.StockDocumentService>();
builder.Services.AddScoped<Pako.Api.Services.PriceListService>();
builder.Services.AddScoped<Pako.Api.Services.PosService>();
builder.Services.AddScoped<Pako.Api.Services.InvoiceDocumentService>();
// ATK SEF fiscalization client (AI 01/2026). Production (hosted) refuses to start without a real
// ATK endpoint, application id and fiscal key; docs/ATK_CERTIFICATION_AUDIT.md "Security".
var strictFiscalConfig = Pako.Api.Services.Fiscal.FiscalHostedPolicy.StrictRequired(builder.Configuration, builder.Environment.IsProduction(), desktop.Enabled);
var atkOptions = Pako.Api.Services.Fiscal.AtkOptions.From(builder.Configuration, strictFiscalConfig);
var allowDevFiscalKey = builder.Configuration.GetValue("Pako:AllowDevFiscalKey", false);
if (allowDevFiscalKey && !builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing"))
{
    throw new InvalidOperationException("Pako:AllowDevFiscalKey is only allowed in Development and Testing. Remove it and set PAKO_FISCAL_KEY.");
}
var fiscalKeyProtector = Pako.Api.Services.Fiscal.FiscalKeyProtector.From(builder.Configuration, allowDevFallback: builder.Environment.IsDevelopment() || allowDevFiscalKey);
if (strictFiscalConfig && !fiscalKeyProtector.HasKey)
{
    throw new InvalidOperationException("PAKO_FISCAL_KEY is required in Production: a base64-encoded 32-byte key that encrypts the fiscal private keys at rest.");
}
builder.Services.AddSingleton(atkOptions);
builder.Services.AddSingleton<Pako.Api.Services.Fiscal.IFiscalKeyProtector>(fiscalKeyProtector);
builder.Services.AddSingleton<Pako.Api.Services.Fiscal.AtkClockDriftMonitor>();
builder.Services.AddTransient<Pako.Api.Services.Fiscal.AtkClockDriftHandler>();
builder.Services.AddScoped<Sef.Fiscal.Xk.Issuing.IFiscalNumbering, Pako.Api.Services.Fiscal.EfFiscalNumbering>();
builder.Services.AddScoped(sp => new Sef.Fiscal.Xk.Issuing.CouponIssuer(sp.GetRequiredService<Sef.Fiscal.Xk.Issuing.IFiscalNumbering>(), atkOptions.SignatureEncoding));
var sefMode = Pako.Api.Services.Sef.SefModeOptions.From(builder.Configuration, builder.Environment.IsDevelopment(), desktop.Enabled);
builder.Services.AddSingleton(sefMode);
var fiscalHostedPolicy = Pako.Api.Services.Fiscal.FiscalHostedPolicy.From(builder.Configuration, builder.Environment.IsProduction(), desktop.Enabled, sefMode);
builder.Services.AddSingleton(fiscalHostedPolicy);
builder.Services.AddScoped<Pako.Api.Services.Sef.InProcessSefGateway>();
builder.Services.AddScoped<Pako.Api.Services.Sef.SefCredentialStore>();
if (sefMode.Mode != Pako.Api.Services.Sef.SefMode.InProcess)
{
    Pako.Api.Services.Sef.SefClientFactory.AddHttpClient(builder.Services, sefMode.BaseUrl!);
    builder.Services.AddScoped<Pako.Api.Services.Sef.SefClientFactory>();
    builder.Services.AddScoped<Pako.Api.Services.Sef.SefCouponSync>();
}
builder.Services.AddScoped<Pako.Api.Services.Sef.SefShadowSummary>();
switch (sefMode.Mode)
{
    case Pako.Api.Services.Sef.SefMode.Remote:
    case Pako.Api.Services.Sef.SefMode.Local:
        builder.Services.AddScoped<Pako.Api.Services.Sef.ISefGateway, Pako.Api.Services.Sef.HttpSefGateway>();
        if (builder.Configuration.GetValue("BackgroundJobs:Enabled", true))
        {
            builder.Services.AddHostedService<Pako.Api.Services.Sef.SefCouponSyncJob>();
        }
        break;
    case Pako.Api.Services.Sef.SefMode.Shadow:
        builder.Services.AddScoped<Pako.Api.Services.Sef.ISefGateway, Pako.Api.Services.Sef.ShadowSefGateway>();
        break;
    default:
        builder.Services.AddScoped<Pako.Api.Services.Sef.ISefGateway>(sp => sp.GetRequiredService<Pako.Api.Services.Sef.InProcessSefGateway>());
        break;
}
builder.Services.AddHttpClient<Sef.Fiscal.Xk.AtkFiscalClient>(client =>
{
    client.BaseAddress = atkOptions.BaseUrl;
    client.Timeout = TimeSpan.FromSeconds(10);
}).AddHttpMessageHandler<Pako.Api.Services.Fiscal.AtkClockDriftHandler>().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    AllowAutoRedirect = false,
    SslOptions = new System.Net.Security.SslClientAuthenticationOptions
    {
        EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
    },
});
builder.Services.AddScoped<Pako.Api.Services.PosReportService>();
builder.Services.AddScoped<Pako.Api.Services.TabService>();
builder.Services.AddScoped<Pako.Api.Services.PosOperatorService>();
builder.Services.AddScoped<Pako.Api.Services.PosDeviceService>();
builder.Services.AddScoped<Pako.Api.Services.AppointmentService>();
builder.Services.AddScoped<Pako.Api.Services.SalesCreditService>();
builder.Services.AddScoped<Pako.Api.Services.PortalService>();
builder.Services.AddScoped<Pako.Api.Hubs.PosNotifier>();
// docs/POS_PLAN.md P3: kitchen screens and floor plans update live.
builder.Services.AddSignalR();
builder.Services.AddScoped<Pako.Api.Services.StockMovementsService>();
builder.Services.AddScoped<Pako.Api.Services.StockReportDataService>();
builder.Services.AddScoped<Pako.Api.Services.PlatformAdminService>();
builder.Services.AddScoped<PlatformBootstrap>();

// E7/E8: email outbox + background jobs. Email:Mode=Log (default) never sends; Smtp needs
// Email:Host etc. (password from Email__Password); Api posts to an HTTP email API (key from
// Email__Api__ApiKey). docs/EMAIL.md. A real mode with an unusable configuration refuses to start.
builder.Services.Configure<Pako.Api.Services.Notifications.EmailOptions>(builder.Configuration.GetSection(Pako.Api.Services.Notifications.EmailOptions.Section));
var emailOptions = builder.Configuration.GetSection(Pako.Api.Services.Notifications.EmailOptions.Section).Get<Pako.Api.Services.Notifications.EmailOptions>()
    ?? new Pako.Api.Services.Notifications.EmailOptions();
if (emailOptions.Problems() is { Count: > 0 } emailProblems)
{
    throw new InvalidOperationException("Email is misconfigured: " + string.Join(" ", emailProblems));
}
if (emailOptions.IsMode(Pako.Api.Services.Notifications.EmailOptions.SmtpMode))
{
    builder.Services.AddTransient<Pako.Api.Services.Notifications.IEmailSender, Pako.Api.Services.Notifications.SmtpEmailSender>();
}
else if (emailOptions.IsMode(Pako.Api.Services.Notifications.EmailOptions.ApiMode))
{
    builder.Services.AddHttpClient<Pako.Api.Services.Notifications.IEmailSender, Pako.Api.Services.Notifications.ApiEmailSender>();
}
else
{
    builder.Services.AddTransient<Pako.Api.Services.Notifications.IEmailSender, Pako.Api.Services.Notifications.LogEmailSender>();
}
builder.Services.AddScoped<Pako.Api.Services.Notifications.NotificationOutbox>();
builder.Services.AddScoped<Pako.Api.Services.Notifications.NotificationRenderer>();
builder.Services.AddScoped<Pako.Api.Services.Notifications.NotificationDispatcher>();
builder.Services.AddScoped<Pako.Api.Services.Notifications.JobLockService>();
builder.Services.AddScoped<Pako.Api.Services.Notifications.IScheduledJob, Pako.Api.Services.Notifications.EdiDeadlineReminderJob>();
builder.Services.AddScoped<Pako.Api.Services.Notifications.IScheduledJob, Pako.Api.Services.Notifications.ContractRemindersJob>();
builder.Services.AddScoped<Pako.Api.Services.Notifications.IScheduledJob, Pako.Api.Services.Notifications.LeaveCarryOverJob>();
builder.Services.AddScoped<Pako.Api.Services.Notifications.IScheduledJob, Pako.Api.Services.Notifications.FirmPayrollDigestJob>();
builder.Services.AddScoped<Pako.Api.Services.Notifications.IScheduledJob, Pako.Api.Services.Notifications.AppointmentReminderJob>();
if (builder.Configuration.GetValue("BackgroundJobs:Enabled", true))
{
    builder.Services.AddHostedService<Pako.Api.Services.Notifications.BackgroundJobsHostedService>();
}

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        };
        // Browsers can't set headers on a WebSocket: the hubs take the token from the query string.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var token = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) && context.HttpContext.Request.Path.StartsWithSegments("/hubs")) context.Token = token;
                return Task.CompletedTask;
            },
        };
    })
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, Pako.Api.Auth.HomeTokenAuthenticationHandler>(
        Pako.Api.Auth.HomeTokenAuthenticationHandler.SchemeName, _ => { });

builder.Services.AddAuthorization(o => o.AddPolicy(Pako.Api.Auth.HomeTokenAuthenticationHandler.Policy, p => p
    .AddAuthenticationSchemes(Pako.Api.Auth.HomeTokenAuthenticationHandler.SchemeName)
    .RequireClaim(Pako.Api.Auth.HomeTokenAuthenticationHandler.HomeIdClaim)));
builder.Services.AddScoped<Pako.Api.Services.Sync.HomeRegistry>();
builder.Services.AddScoped<Pako.Api.Services.Sync.NetworkStockService>();
builder.Services.AddSingleton(syncOptions);
builder.Services.AddScoped<Pako.Api.Services.Sync.SyncLinkService>();
builder.Services.AddSingleton(_ => new Pako.Api.Services.Sync.EpochWitness(desktop.DataDirectory ?? string.Empty));
builder.Services.AddScoped<Pako.Api.Services.Sync.HomeEpochs>();
builder.Services.AddScoped<Pako.Api.Services.Sync.SyncIngest>();
builder.Services.AddScoped<Pako.Api.Services.Sync.MasterFeed>();
builder.Services.AddScoped<Pako.Api.Services.Sync.PilotMigration>();
Pako.Api.Services.Sync.HomeTransfers.Register(builder.Services);
if (syncOptions.Paired)
{
    builder.Services.AddSingleton<Pako.Api.Services.Sync.SyncCaptureSignal>();
    builder.Services.AddSingleton<Pako.Infrastructure.Sync.ISyncCaptureSignal>(sp => sp.GetRequiredService<Pako.Api.Services.Sync.SyncCaptureSignal>());
    Pako.Api.Services.Sync.SyncCloudClient.Register(builder.Services, syncOptions);
    builder.Services.AddScoped<Pako.Api.Services.Sync.IdTranslator>();
    builder.Services.AddScoped<Pako.Api.Services.Sync.SyncUploader>();
    builder.Services.AddScoped<Pako.Api.Services.Sync.IUploadRound>(sp => sp.GetRequiredService<Pako.Api.Services.Sync.SyncUploader>());
    builder.Services.AddScoped<Pako.Api.Services.Sync.SyncHeartbeat>();
    builder.Services.AddScoped<Pako.Api.Services.Sync.IHeartbeatSender>(sp => sp.GetRequiredService<Pako.Api.Services.Sync.SyncHeartbeat>());
    builder.Services.AddSingleton<Pako.Api.Services.Sync.MasterPullSignal>();
    builder.Services.AddScoped<Pako.Api.Services.Sync.MasterApplier>();
    builder.Services.AddScoped<Pako.Api.Services.Sync.MasterPuller>();
    if (builder.Configuration.GetValue("BackgroundJobs:Enabled", true))
    {
        builder.Services.AddHostedService<Pako.Api.Services.Sync.SyncUploadJob>();
        builder.Services.AddHostedService<Pako.Api.Services.Sync.CheckpointJob>();
    }
}
if (!desktop.Enabled && builder.Configuration.GetValue<bool>("Sync:CloudEnabled") && builder.Configuration.GetValue("BackgroundJobs:Enabled", true))
{
    builder.Services.AddHostedService<Pako.Api.Services.Sync.SyncHomeStatusJob>();
}
builder.Services.AddSingleton<Pako.Infrastructure.Sync.ISyncSide>(syncOptions.Paired
    ? Pako.Infrastructure.Sync.ISyncSide.Home(syncOptions.HomeId!.Value, syncOptions.LocalCompanyId)
    : !desktop.Enabled && builder.Configuration.GetValue<bool>("Sync:CloudEnabled")
        ? Pako.Infrastructure.Sync.ISyncSide.Cloud
        : Pako.Infrastructure.Sync.ISyncSide.Off);

var app = builder.Build();

// Development: keep the local database on the committed demo set (backend/seed, docs/COMPANY_TYPES.md).
await Pako.Api.Services.DemoDatabaseSync.RunAsync(app.Configuration, app.Environment, app.Logger);

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<PakoDbContext>();
    if (desktop.Enabled)
    {
        var unknown = await Pako.Api.Desktop.SchemaGuard.UnknownAppliedMigrationsAsync(db.Database);
        if (unknown.Count > 0)
        {
            var message = Pako.Api.Desktop.SchemaGuard.NewerSchemaMessage(unknown);
            app.Logger.LogCritical("{Message}", message);
            Console.Error.WriteLine(message);
            Environment.ExitCode = Pako.Api.Desktop.SchemaGuard.NewerSchemaExitCode;
            return;
        }
    }
    var migrationConnection = app.Configuration.GetConnectionString("Migrations");
    if (string.IsNullOrWhiteSpace(migrationConnection))
    {
        db.Database.Migrate();
    }
    else
    {
        var migrationOptions = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<PakoDbContext>()
            .UseNpgsql(migrationConnection)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning))
            .Options;
        using var migrator = new PakoDbContext(migrationOptions);
        migrator.Database.Migrate();
    }
    if (fiscalHostedPolicy.SigningDisabled)
    {
        app.Logger.LogWarning("Fiscal:HostedSigning is false: hosted fiscal onboarding and coupon signing are refused. Coupons are issued on the desktop only.");
    }
    else if (!fiscalKeyProtector.HasKey)
    {
        app.Logger.LogWarning("PAKO_FISCAL_KEY is not set: fiscal onboarding and server-side coupon signing are unavailable until it is configured.");
    }
    else
    {
        await Pako.Api.Services.Fiscal.FiscalKeyMigration.RunAsync(db, fiscalKeyProtector, app.Logger);
    }
    // The first administrator, once per database (docs/PLATFORM_ADMIN.md "First run").
    await scope.ServiceProvider.GetRequiredService<PlatformBootstrap>().RunAsync();
    await scope.ServiceProvider.GetRequiredService<Pako.Api.Services.Sync.SyncLinkService>().EnsureAsync();
    if (syncOptions.Paired)
    {
        await scope.ServiceProvider.GetRequiredService<Pako.Api.Services.Sync.HomeEpochs>().CheckAtStartupAsync();
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseExceptionHandler();

var supportedCultures = new[] { new CultureInfo("en"), new CultureInfo("sq") };
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new RequestCulture("en"),
    SupportedCultures = supportedCultures,
    SupportedUICultures = supportedCultures
});

if (desktop.Enabled)
{
    app.UseMiddleware<Pako.Api.Desktop.LaunchSecretMiddleware>();
    app.UseDefaultFiles();
    app.UseStaticFiles();
    if (!string.IsNullOrWhiteSpace(desktop.DataDirectory))
    {
        Directory.CreateDirectory(uploads.Root);
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(uploads.Root),
            RequestPath = Pako.Api.Services.UploadStorage.RequestPath,
            OnPrepareResponse = Pako.Api.Services.UploadStorage.ApplySandboxHeaders,
        });
    }
    app.UseRouting();
}
else
{
    app.UseHttpsRedirection();
    var hostedUploads = Path.Combine(app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot"), "uploads");
    Directory.CreateDirectory(hostedUploads);
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(hostedUploads),
        RequestPath = Pako.Api.Services.UploadStorage.RequestPath,
        OnPrepareResponse = Pako.Api.Services.UploadStorage.ApplySandboxHeaders,
    });
    app.UseStaticFiles();
}

if (!desktop.Enabled)
{
    app.UseCors(CorsPolicy);
}

app.UseRateLimiter();
app.UseAuthentication();
if (desktop.Enabled && desktop.TillPort > 0)
{
    app.UseMiddleware<Pako.Api.Desktop.TillNetworkMiddleware>();
}
app.UseAuthorization();

app.MapControllers();
app.MapHub<Pako.Api.Hubs.PosHub>("/hubs/pos");

if (desktop.Enabled)
{
    app.MapGet("/healthz", async (PakoDbContext db, HttpContext context) =>
    {
        var applied = await db.Database.GetAppliedMigrationsAsync();
        // On the till port it also says what it is, so a till PC looking for the main PC on
        // the shop network can find it and show its name (desktop till mode).
        return desktop.IsTillRequest(context)
            ? Results.Ok(new { status = "ok", schemaVersion = applied.LastOrDefault() ?? string.Empty, app = "pako", machine = Environment.MachineName })
            : Results.Ok(new { status = "ok", schemaVersion = applied.LastOrDefault() ?? string.Empty });
    });
    app.MapFallbackToFile("{*path:regex(^(?!api(/|$)|hubs(/|$))(?!.*[.][^/]*$).*$)}", "index.html");
}

app.Run();

public partial class Program;
