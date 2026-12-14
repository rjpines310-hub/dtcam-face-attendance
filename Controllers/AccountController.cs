using System.Security.Claims;
using FaceAttendanceSystem.Data;
using FaceAttendanceSystem.Models;
using FaceAttendanceSystem.Services;
using FaceAttendanceSystem.ViewModels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendanceSystem.Controllers;

public class AccountController : Controller
{
    private readonly ApplicationDbContext _context;

    public AccountController(ApplicationDbContext context)
    {
        _context = context;
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Login(string? returnUrl = null)
    {
        var result = await HttpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (result?.Principal?.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Home");

        ViewData["ReturnUrl"] = returnUrl;
        return View();
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public async Task<IActionResult> Login(LoginViewModel model, string? returnUrl = null)
    {
        if (!ModelState.IsValid)
        {
            ViewData["ReturnUrl"] = returnUrl;
            return View(model);
        }

        // No default admin is ever created here; see AdminSeeder.
        var admin = await _context.Admins
            .FirstOrDefaultAsync(a => a.Username == model.Username);

        if (admin != null && LoginLockout.IsLocked(admin.LockoutEndUtc, out var minutesLeft))
        {
            ModelState.AddModelError(string.Empty, LoginLockout.LockedMessage(minutesLeft));
            ViewData["ReturnUrl"] = returnUrl;
            return View(model);
        }

        if (admin == null || !PasswordHasher.VerifyPassword(model.Password, admin.PasswordHash))
        {
            var message = "Invalid username or password.";
            if (admin != null)
            {
                var failed = admin.FailedLoginCount;
                var lockoutEnd = admin.LockoutEndUtc;
                if (LoginLockout.RegisterFailure(ref failed, ref lockoutEnd))
                    message = LoginLockout.LockedMessage((int)LoginLockout.LockoutDuration.TotalMinutes);
                admin.FailedLoginCount = failed;
                admin.LockoutEndUtc = lockoutEnd;
                await _context.SaveChangesAsync();
            }

            ModelState.AddModelError(string.Empty, message);
            ViewData["ReturnUrl"] = returnUrl;
            return View(model);
        }

        if (!model.TermsAccepted)
        {
            ModelState.AddModelError(string.Empty, "You must accept the Terms and Conditions to log in.");
            ViewData["ReturnUrl"] = returnUrl;
            return View(model);
        }

        admin.FailedLoginCount = 0;
        admin.LockoutEndUtc = null;

        var sessionId = Guid.NewGuid().ToString("N");
        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
        var userAgent = Request.Headers["User-Agent"].ToString();

        _context.AdminSessions.Add(new AdminSession
        {
            AdminId = admin.Id,
            SessionId = sessionId,
            IpAddress = ipAddress,
            UserAgent = userAgent,
            ExpiresAt = model.RememberMe ? DateTime.UtcNow.AddDays(7) : DateTime.UtcNow.AddHours(8),
            IsRevoked = false
        });

        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.Name, admin.Username),
            new Claim(ClaimTypes.NameIdentifier, admin.Id.ToString()),
            new Claim("DisplayName", admin.DisplayName),
            new Claim("SessionId", sessionId)
        };

        var claimsIdentity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var authProperties = new AuthenticationProperties
        {
            IsPersistent = model.RememberMe,
            ExpiresUtc = model.RememberMe ? DateTimeOffset.UtcNow.AddDays(7) : DateTimeOffset.UtcNow.AddHours(8)
        };

        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(claimsIdentity),
            authProperties);

        await _context.SaveChangesAsync();

        TempData["Success"] = $"Welcome back, {admin.DisplayName}!";

        // Ask for camera + location once per login session. The popup is
        // dismissible, so this is a prompt, not a gate.
        HttpContext.Session.SetString("PromptPermissionsOnLoad", "true");

        // A seeded/default password must be replaced before anything else.
        if (admin.MustChangePassword)
        {
            TempData["Success"] = "Please set a new password before continuing.";
            return RedirectToAction(nameof(ChangePassword));
        }

        // Land on the dashboard. Previously login redirected to
        // GrantPermissions, which blocked the whole app behind a camera
        // prompt; the permission popup is now raised by the feature that
        // actually needs it.
        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            return Redirect(returnUrl);

        return RedirectToAction("Index", "Home");
    }

    /// <summary>
    /// Optional page for pre-granting camera/location access. Not a gate:
    /// every screen works without visiting it.
    /// </summary>
    [HttpGet]
    [Authorize]
    public IActionResult GrantPermissions()
    {
        return View("~/Views/Shared/GrantPermissions.cshtml");
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    [ActionName("GrantPermissions")]
    public IActionResult GrantPermissionsPost()
    {
        HttpContext.Session.SetString("PermissionsGranted", "true");
        return RedirectToAction("Index", "Home");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> Logout()
    {
        var sessionId = User.FindFirst("SessionId")?.Value;
        if (!string.IsNullOrEmpty(sessionId))
        {
            var session = await _context.AdminSessions
                .FirstOrDefaultAsync(s => s.SessionId == sessionId);

            if (session != null)
            {
                session.IsRevoked = true;
                session.RevokedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
            }
        }

        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        TempData["Success"] = "You have been logged out.";
        return RedirectToAction("Login");
    }

    [HttpGet]
    [Authorize]
    public async Task<IActionResult> ChangePassword()
    {
        var admin = await GetCurrentAdminAsync();
        if (admin == null)
            return RedirectToAction(nameof(Login));

        ViewData["MustChange"] = admin.MustChangePassword;
        return View(new AdminChangePasswordViewModel());
    }

    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public async Task<IActionResult> ChangePassword(AdminChangePasswordViewModel model)
    {
        var admin = await GetCurrentAdminAsync();
        if (admin == null)
            return RedirectToAction(nameof(Login));

        ViewData["MustChange"] = admin.MustChangePassword;

        if (!ModelState.IsValid)
            return View(model);

        if (!PasswordHasher.VerifyPassword(model.CurrentPassword, admin.PasswordHash))
        {
            ModelState.AddModelError(nameof(model.CurrentPassword), "Current password is incorrect.");
            return View(model);
        }

        if (model.NewPassword == model.CurrentPassword)
        {
            ModelState.AddModelError(nameof(model.NewPassword), "The new password must be different from the current one.");
            return View(model);
        }

        var policyError = PasswordPolicy.Validate(model.NewPassword, admin.Username);
        if (policyError != null)
        {
            ModelState.AddModelError(nameof(model.NewPassword), policyError);
            return View(model);
        }

        admin.PasswordHash = PasswordHasher.HashPassword(model.NewPassword);
        admin.MustChangePassword = false;
        admin.PasswordChangedAtUtc = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        TempData["Success"] = "Password changed successfully.";
        return RedirectToAction("Index", "Home");
    }

    private async Task<Admin?> GetCurrentAdminAsync()
    {
        if (!int.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var adminId))
            return null;
        return await _context.Admins.FindAsync(adminId);
    }
}
