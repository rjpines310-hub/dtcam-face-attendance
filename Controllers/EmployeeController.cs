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
using System.Security.Claims;

namespace FaceAttendanceSystem.Controllers;

// Every action requires a signed-in employee unless it is explicitly marked
// [AllowAnonymous] (only Login). Do NOT put [AllowAnonymous] on this class:
// it overrides every [Authorize] below and exposes the whole portal.
[Authorize(AuthenticationSchemes = EmployeeScheme)]
public class EmployeeController : Controller
{
    public const string EmployeeScheme = "EmployeeCookie";

    private readonly ApplicationDbContext _context;
    private readonly CheckInService _checkInService;
    private readonly LivenessChallengeService _challengeService;

    public EmployeeController(
        ApplicationDbContext context,
        CheckInService checkInService,
        LivenessChallengeService challengeService)
    {
        _context = context;
        _checkInService = checkInService;
        _challengeService = challengeService;
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Login(string? returnUrl = null)
    {
        var result = await HttpContext.AuthenticateAsync(EmployeeScheme);
        if (result?.Principal?.Identity?.IsAuthenticated == true)
            return RedirectToAction("Dashboard");

        ViewData["ReturnUrl"] = returnUrl;
        return View();
    }

    [HttpPost]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public async Task<IActionResult> Login(EmployeeLoginViewModel model, string? returnUrl = null)
    {
        if (!ModelState.IsValid)
        {
            ViewData["ReturnUrl"] = returnUrl;
            return View(model);
        }

        var employee = await _context.Employees
            .FirstOrDefaultAsync(e => e.Email == model.Email);

        if (employee != null && LoginLockout.IsLocked(employee.LockoutEndUtc, out var minutesLeft))
        {
            ModelState.AddModelError(string.Empty, LoginLockout.LockedMessage(minutesLeft));
            ViewData["ReturnUrl"] = returnUrl;
            return View(model);
        }

        if (employee == null || string.IsNullOrEmpty(employee.PasswordHash) ||
            !PasswordHasher.VerifyPassword(model.Password, employee.PasswordHash))
        {
            var message = "Invalid email or password.";
            if (employee != null)
            {
                var failed = employee.FailedLoginCount;
                var lockoutEnd = employee.LockoutEndUtc;
                if (LoginLockout.RegisterFailure(ref failed, ref lockoutEnd))
                    message = LoginLockout.LockedMessage((int)LoginLockout.LockoutDuration.TotalMinutes);
                employee.FailedLoginCount = failed;
                employee.LockoutEndUtc = lockoutEnd;
                await _context.SaveChangesAsync();
            }

            ModelState.AddModelError(string.Empty, message);
            ViewData["ReturnUrl"] = returnUrl;
            return View(model);
        }

        if (!employee.IsActive)
        {
            ModelState.AddModelError(string.Empty, "This account is inactive. Please contact the administrator.");
            ViewData["ReturnUrl"] = returnUrl;
            return View(model);
        }

        if (!model.TermsAccepted)
        {
            ModelState.AddModelError(string.Empty, "You must accept the Terms and Conditions to log in.");
            ViewData["ReturnUrl"] = returnUrl;
            return View(model);
        }

        if (employee.FailedLoginCount != 0 || employee.LockoutEndUtc != null)
        {
            employee.FailedLoginCount = 0;
            employee.LockoutEndUtc = null;
            await _context.SaveChangesAsync();
        }

        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.Name, employee.Email ?? string.Empty),
            new Claim(ClaimTypes.NameIdentifier, employee.Id.ToString()),
            new Claim("FullName", employee.FullName),
            new Claim("EmployeeId", employee.EmployeeId)
        };

        var claimsIdentity = new ClaimsIdentity(claims, EmployeeScheme);
        var authProperties = new AuthenticationProperties
        {
            IsPersistent = model.RememberMe,
            ExpiresUtc = model.RememberMe ? DateTimeOffset.UtcNow.AddDays(7) : DateTimeOffset.UtcNow.AddHours(8)
        };

        await HttpContext.SignInAsync(
            EmployeeScheme,
            new ClaimsPrincipal(claimsIdentity),
            authProperties);

        TempData["Success"] = $"Welcome, {employee.FullName}!";

        // Ask for camera + location once per login session. The popup is
        // dismissible, so this is a prompt, not a gate.
        HttpContext.Session.SetString("PromptPermissionsOnLoad", "true");

        // Land on the dashboard rather than the permission gate; see the
        // equivalent change in AccountController.Login.
        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            return Redirect(returnUrl);

        return RedirectToAction("Dashboard");
    }

    /// <summary>
    /// Optional page for pre-granting camera/location access. Not a gate.
    /// </summary>
    [HttpGet]
    public IActionResult GrantPermissions()
    {
        return View("~/Views/Shared/GrantPermissions.cshtml");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ActionName("GrantPermissions")]
    public IActionResult GrantPermissionsPost()
    {
        HttpContext.Session.SetString("PermissionsGranted", "true");
        return RedirectToAction("Dashboard");
    }

    public async Task<IActionResult> Dashboard()
    {
        // No permission gate — the dashboard is always reachable.
        var employeeId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(employeeId))
            return RedirectToAction("Login");

        var employee = await _context.Employees.FindAsync(int.Parse(employeeId));
        if (employee == null)
            return RedirectToAction("Login");

        var recentRecords = await _context.Attendances
            .Include(a => a.Schedule)
            .Where(a => a.EmployeeId == employee.Id)
            .OrderByDescending(a => a.TimeRecorded)
            .Take(3)
            .ToListAsync();

        ViewBag.EmployeeName = employee.FullName;
        ViewBag.AttendanceRate = employee.AttendanceRate;
        ViewBag.TotalLogIns = employee.TotalLogIns;
        ViewBag.TotalAbsents = employee.TotalAbsents;
        ViewBag.TotalLates = employee.TotalLates;
        ViewBag.RecentRecords = recentRecords;

        return View();
    }

    [HttpGet]
    public async Task<IActionResult> Schedules()
    {
        var employeeId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(employeeId))
            return RedirectToAction("Login");

        var employee = await _context.Employees.FindAsync(int.Parse(employeeId));
        if (employee == null)
            return RedirectToAction("Login");

        var assignments = await _context.ScheduleEmployeeAssignments
            .Include(a => a.Schedule)
            .Where(a => a.EmployeeId == employee.Id)
            .OrderByDescending(a => a.Schedule.Date)
            .ThenBy(a => a.Schedule.StartTime)
            .ToListAsync();

        ViewBag.EmployeeName = employee.FullName;
        ViewBag.Schedules = assignments.Select(a => a.Schedule).ToList();
        return View();
    }

    [HttpGet]
    public async Task<IActionResult> Records()
    {
        var employeeId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(employeeId))
            return RedirectToAction("Login");

        var employee = await _context.Employees.FindAsync(int.Parse(employeeId));
        if (employee == null)
            return RedirectToAction("Login");

        var attendanceRecords = await _context.Attendances
            .Include(a => a.Schedule)
            .Where(a => a.EmployeeId == employee.Id)
            .OrderByDescending(a => a.TimeRecorded)
            .ToListAsync();

        ViewBag.EmployeeName = employee.FullName;
        ViewBag.AttendanceRecords = attendanceRecords;
        return View();
    }

    [HttpGet]
    public IActionResult CheckIn()
    {
        return View();
    }

    /// <summary>Issues a single-use head-turn challenge for the next check-in.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.CheckIn)]
    public IActionResult LivenessChallenge()
    {
        var challenge = _challengeService.Issue(HttpContext.Session);
        return Json(new { challengeId = challenge.Id, direction = challenge.Direction, expiresIn = challenge.ExpiresInSeconds });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.CheckIn)]
    [RequestSizeLimit(40 * 1024 * 1024)]
    public async Task<IActionResult> Recognize([FromBody] RecognizeRequest request)
    {
        // Only the signed-in employee's own face can match.
        if (!int.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var employeeId))
            return Unauthorized();

        var outcome = await _checkInService.ProcessAsync(request, HttpContext.Session, employeeId);
        return Json(outcome);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(EmployeeScheme);
        TempData["Success"] = "You have been logged out.";
        return RedirectToAction("Login");
    }

    [HttpGet]
    public IActionResult Privacy()
    {
        return View();
    }

    [HttpGet]
    public IActionResult ChangePassword()
    {
        return View();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(string currentPassword, string newPassword)
    {
        var employeeId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(employeeId))
            return RedirectToAction("Login");

        var employee = await _context.Employees.FindAsync(int.Parse(employeeId));
        if (employee == null)
            return RedirectToAction("Login");

        if (string.IsNullOrWhiteSpace(currentPassword) || string.IsNullOrWhiteSpace(newPassword))
        {
            ViewData["Error"] = "Both current and new password are required.";
            return View();
        }

        if (newPassword.Length < 6)
        {
            ViewData["Error"] = "New password must be at least 6 characters.";
            return View();
        }

        if (string.IsNullOrEmpty(employee.PasswordHash) || !PasswordHasher.VerifyPassword(currentPassword, employee.PasswordHash))
        {
            ViewData["Error"] = "Current password is incorrect.";
            return View();
        }

        employee.PasswordHash = PasswordHasher.HashPassword(newPassword);
        await _context.SaveChangesAsync();

        TempData["Success"] = "Password changed successfully.";
        return RedirectToAction("Dashboard");
    }
}
