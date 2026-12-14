using System.Threading.RateLimiting;
using FaceAttendanceSystem.Data;
using FaceAttendanceSystem.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllersWithViews();

// Cookie-based authentication
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
})
.AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
{
    options.Cookie.Name = "FaceAttendanceSystem.Auth";
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Account/Login";
    options.ExpireTimeSpan = TimeSpan.FromDays(7);
    options.SlidingExpiration = true;
    options.Events = ApiAwareCookieEvents();
})
.AddCookie("EmployeeCookie", options =>
{
    options.Cookie.Name = "FaceAttendanceSystem.EmployeeAuth";
    options.LoginPath = "/Employee/Login";
    options.LogoutPath = "/Employee/Logout";
    options.AccessDeniedPath = "/Employee/Login";
    options.ExpireTimeSpan = TimeSpan.FromDays(7);
    options.SlidingExpiration = true;
    options.Events = ApiAwareCookieEvents();
});

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseMySql(
        connectionString,
        ServerVersion.AutoDetect(connectionString)));

builder.Services.AddScoped<ImageStorageService>();
builder.Services.AddScoped<AttendanceService>();
builder.Services.AddScoped<EmployeeDeletionService>();
builder.Services.AddScoped<GeofenceService>();
builder.Services.AddScoped<CheckInService>();
builder.Services.AddSingleton<LivenessChallengeService>();

// Attendance configuration (late grace period, etc.)
builder.Services.Configure<AttendanceOptions>(
    builder.Configuration.GetSection(AttendanceOptions.SectionName));

// Face recognition API configuration
builder.Services.Configure<FaceRecognitionOptions>(
    builder.Configuration.GetSection("FaceRecognition"));

builder.Services.AddHttpClient<FaceRecognitionService>(client =>
{
    var apiUrl = builder.Configuration["FaceRecognition:ApiUrl"];
    if (!string.IsNullOrWhiteSpace(apiUrl))
        client.BaseAddress = new Uri(apiUrl);
    client.Timeout = TimeSpan.FromSeconds(30);

    // Shared secret so only this app can call the Python face service.
    var apiKey = builder.Configuration["FaceRecognition:ApiKey"];
    if (!string.IsNullOrWhiteSpace(apiKey))
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
});

// Per-IP rate limiting on sign-in and face check-in (see RateLimitPolicies).
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
        await context.HttpContext.Response.WriteAsync(
            "Too many attempts. Please wait a minute and try again.", token);
    };

    options.AddPolicy(RateLimitPolicies.Login, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

    options.AddPolicy(RateLimitPolicies.CheckIn, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// Behind nginx: take the real client IP / scheme from X-Forwarded-*.
// Only loopback (nginx on the same host) is trusted by default.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
});

builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.Cookie.Name = "FaceAttendanceSystem.Session";
    options.IdleTimeout = TimeSpan.FromDays(7);
    options.Cookie.HttpOnly = true;
});
var app = builder.Build();

app.UseForwardedHeaders();

// Create the first admin from configuration and flag default passwords.
await AdminSeeder.RunAsync(app.Services, app.Configuration, app.Logger);

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();

// Admin device lock: admin pages are only reachable from PCs holding the admin
// client certificate. nginx verifies the certificate and always overwrites the
// X-Admin-Device header with the result ("SUCCESS" only when valid), so clients
// cannot fake it. The employee portal (/Employee/*) and static files stay open.
if (builder.Configuration.GetValue<bool>("AdminDeviceLock:Enabled"))
{
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path;
        var isPublic = path.StartsWithSegments("/Employee") || path.StartsWithSegments("/Home/Error");
        var isAdminDevice = context.Request.Headers["X-Admin-Device"] == "SUCCESS";

        if (isPublic || isAdminDevice)
        {
            await next();
            return;
        }

        if (path == "/")
        {
            context.Response.Redirect("/Employee/Login");
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Admin access is only allowed from authorized devices.");
    });
}

app.UseRouting();

app.UseRateLimiter();

app.UseSession();

app.UseAuthentication();
app.UseAuthorization();

// An admin on a seeded/default password can reach only ChangePassword and
// Logout until the password is replaced. Checked against the DB so a cookie
// issued before the flag was set cannot bypass it.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    if (context.User.Identity?.IsAuthenticated == true &&
        !path.StartsWithSegments("/Employee") &&
        !path.StartsWithSegments("/Account/ChangePassword") &&
        !path.StartsWithSegments("/Account/Logout") &&
        !path.StartsWithSegments("/Home/Error") &&
        int.TryParse(context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var adminId))
    {
        var db = context.RequestServices.GetRequiredService<ApplicationDbContext>();
        var mustChange = await db.Admins
            .Where(a => a.Id == adminId)
            .Select(a => a.MustChangePassword)
            .FirstOrDefaultAsync();

        if (mustChange)
        {
            context.Response.Redirect("/Account/ChangePassword");
            return;
        }
    }

    await next();
});

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();

// fetch()/JSON callers (face check-in) get a plain 401/403 instead of being
// redirected to the HTML login page, so the browser shows a real error.
static CookieAuthenticationEvents ApiAwareCookieEvents()
{
    static bool IsApiRequest(HttpRequest request) =>
        request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase) ||
        (request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) ?? false);

    return new CookieAuthenticationEvents
    {
        OnRedirectToLogin = context =>
        {
            if (IsApiRequest(context.Request))
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else
                context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        },
        OnRedirectToAccessDenied = context =>
        {
            if (IsApiRequest(context.Request))
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
            else
                context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        }
    };
}
