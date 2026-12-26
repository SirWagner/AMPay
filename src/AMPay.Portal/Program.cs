using Microsoft.AspNetCore.DataProtection;
using System.Threading.RateLimiting;
using AMPay.Domain.Credit;
using AMPay.Portal.Controllers;
using AMPay.Portal.Data;
using AMPay.Portal.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

// Same reason as AM-Pay: one number format, whatever the host's regional settings.
var culture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;

var builder = WebApplication.CreateBuilder(args);

// Sign-in cookies survive deploys and restarts: one fixed application name (not the install
// path, which can change per deploy) and, on Azure, keys kept in the persistent HOME share.
{
    var dataProtection = builder.Services.AddDataProtection().SetApplicationName("AMPay.Portal");
    if (Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME") is not null && Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home)
        dataProtection.PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(home, "data-protection-keys", "AMPay.Portal")));
}

builder.Services.Configure<PortalOptions>(builder.Configuration.GetSection(PortalOptions.SectionName));
var portal = builder.Configuration.GetSection(PortalOptions.SectionName).Get<PortalOptions>() ?? new PortalOptions();

// A development key on a public server would hand anyone AM-Pay's view of every application.
if (!builder.Environment.IsDevelopment() &&
    (string.IsNullOrWhiteSpace(portal.ApiKey) || portal.ApiKey.StartsWith("dev-", StringComparison.OrdinalIgnoreCase) || portal.ApiKey.Length < 32))
{
    throw new InvalidOperationException(
        "Portal:ApiKey must be set to a strong secret (32+ characters, from Key Vault) outside Development.");
}

builder.Services.AddDbContext<PortalDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Portal"), sql => sql.EnableRetryOnFailure()));

// The same pricing engine AM-Pay uses, and the same statutory limits.
builder.Services.AddScoped<ILoanPricingService, LoanPricingService>();

builder.Services.AddScoped<OtpService>();
builder.Services.AddScoped<EstimateService>();
builder.Services.AddSingleton<PortalDocumentStore>();
builder.Services.AddScoped<ApiKeyFilter>();

builder.Services.AddAuthentication(ApplicantClaims.Scheme)
    .AddCookie(ApplicantClaims.Scheme, o =>
    {
        o.Cookie.Name = ".ampay.portal";
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.ExpireTimeSpan = TimeSpan.FromHours(2);
        o.SlidingExpiration = true;
        // Sign-in is per lender, so there is no single login page; the controllers redirect.
        o.Events = new CookieAuthenticationEvents
        {
            OnRedirectToLogin = ctx =>
            {
                // /a/{code}/account or /application: sign in with that lender, then land there.
                var parts = (ctx.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
                var valid = parts.Length >= 2 && parts[0] == "a" && AMPay.Domain.Portal.PortalApi.IsValidLenderCode(parts[1].ToUpperInvariant());
                ctx.Response.Redirect(valid
                    ? $"/a/{parts[1]}/start" + (parts.Length > 2 && parts[2] == "account" ? "?to=account" : "")
                    : "/");
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    static string Key(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    options.AddPolicy(PortalRateLimits.Pages, http => RateLimitPartition.GetFixedWindowLimiter(Key(http),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1) }));
    options.AddPolicy(PortalRateLimits.Codes, http => RateLimitPartition.GetFixedWindowLimiter(Key(http),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(10) }));
    options.AddPolicy(PortalRateLimits.Api, http => RateLimitPartition.GetFixedWindowLimiter(Key(http),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.AddControllersWithViews();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.MapGet("/healthz", async (PortalDbContext db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct) ? Results.Text("ok") : Results.Text("database unreachable", statusCode: 503));

// The portal's own database, migrated on start. It never touches AM-Pay's.
// A paused free-tier database takes minutes to wake: wait for it rather than crash.
var startupLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
for (var attempt = 1; ; attempt++)
{
    try
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PortalDbContext>().Database.MigrateAsync();
        break;
    }
    catch (Exception ex) when (attempt < 16 && ex is not OperationCanceledException)
    {
        startupLog.LogWarning("Database not ready (attempt {Attempt}): {Message} Retrying in 30 seconds.",
            attempt, ex.GetBaseException().Message);
        await Task.Delay(TimeSpan.FromSeconds(30));
    }
}

app.Run();
