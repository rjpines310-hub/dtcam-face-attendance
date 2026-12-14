using System.Text.Json;
using FaceAttendanceSystem.Data;
using FaceAttendanceSystem.Models;
using FaceAttendanceSystem.Services;
using FaceAttendanceSystem.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendanceSystem.Controllers;

[Authorize]
public class AttendanceController : Controller
{
    private readonly ApplicationDbContext _context;
    private readonly AttendanceService _attendanceService;
    private readonly CheckInService _checkInService;
    private readonly LivenessChallengeService _challengeService;

    public AttendanceController(
        ApplicationDbContext context,
        AttendanceService attendanceService,
        CheckInService checkInService,
        LivenessChallengeService challengeService)
    {
        _context = context;
        _attendanceService = attendanceService;
        _checkInService = checkInService;
        _challengeService = challengeService;
    }

    public async Task<IActionResult> Index()
    {
        var attendances = await _context.Attendances
            .Include(a => a.Employee)
            .Include(a => a.Schedule)
            .OrderByDescending(a => a.TimeRecorded)
            .ToListAsync();

        return View(attendances);
    }

    public async Task<IActionResult> Today()
    {
        var today = DateTime.Today;
        var attendances = await _context.Attendances
            .Include(a => a.Employee)
            .Include(a => a.Schedule)
            .Where(a => a.TimeRecorded.Date == today)
            .OrderByDescending(a => a.TimeRecorded)
            .ToListAsync();

        return View(attendances);
    }

    public IActionResult CheckIn()
    {
        return View();
    }

    /// <summary>Issues a single-use head-turn challenge for the next kiosk check-in.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.CheckIn)]
    public IActionResult LivenessChallenge()
    {
        var challenge = _challengeService.Issue(HttpContext.Session);
        return Json(new { challengeId = challenge.Id, direction = challenge.Direction, expiresIn = challenge.ExpiresInSeconds });
    }

    // Kiosk check-in (attendance.js): any active employee may be recognized,
    // but liveness and the geofence are enforced exactly as in the portal.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimitPolicies.CheckIn)]
    [RequestSizeLimit(40 * 1024 * 1024)]
    public async Task<IActionResult> Recognize([FromBody] RecognizeRequest request)
    {
        var outcome = await _checkInService.ProcessAsync(request, HttpContext.Session, requiredEmployeeId: null);
        return Json(outcome);
    }

    [HttpGet]
    public async Task<IActionResult> DebugSchedule(int employeeId)
    {
        var now = DateTime.Now;
        var today = now.Date;

        var assignments = await _context.ScheduleEmployeeAssignments
            .Include(a => a.Schedule)
            .Where(a => a.EmployeeId == employeeId)
            .ToListAsync();

        var result = assignments.Select(a => new
        {
            ScheduleId = a.ScheduleId,
            Title = a.Schedule.Title,
            Date = a.Schedule.Date.ToString("yyyy-MM-dd"),
            StartTime = a.Schedule.StartTime.ToString(@"hh\:mm"),
            EndTime = a.Schedule.EndTime.ToString(@"hh\:mm"),
            IsActive = a.Schedule.IsActive,
            MatchToday = a.Schedule.Date.Date == today
        }).ToList();

        return Json(new
        {
            today = today.ToString("yyyy-MM-dd"),
            now = now.ToString("yyyy-MM-dd HH:mm"),
            assignments = result
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CheckIn(int employeeId, int scheduleId)
    {
        var employee = await _context.Employees.FindAsync(employeeId);
        var schedule = await _context.Schedules.FindAsync(scheduleId);

        if (employee == null || schedule == null)
        {
            TempData["Error"] = "Please select a valid staff member and schedule.";
            return RedirectToAction(nameof(CheckIn));
        }

        var isAssigned = await _context.ScheduleEmployeeAssignments
            .AnyAsync(a => a.ScheduleId == scheduleId && a.EmployeeId == employeeId);

        if (!isAssigned)
        {
            TempData["Error"] = "This employee is not assigned to the selected schedule.";
            return RedirectToAction(nameof(CheckIn));
        }

        var alreadyRecorded = await _context.Attendances.AnyAsync(a =>
            a.EmployeeId == employeeId &&
            a.ScheduleId == scheduleId);

        if (alreadyRecorded)
        {
            TempData["Error"] = "Attendance is already recorded for this activity.";
            return RedirectToAction(nameof(CheckIn));
        }

        var now = DateTime.Now;

        var status = _attendanceService.DetermineStatus(
            now, schedule.StartDateTime, schedule.LateGracePeriodMinutes);

        var attendance = new Attendance
        {
            EmployeeId = employeeId,
            ScheduleId = scheduleId,
            TimeRecorded = now,
            Status = status,
            Subject = schedule.Title,
            ConfidenceScore = 0
        };

        _context.Attendances.Add(attendance);
        await _context.SaveChangesAsync();

        TempData["Success"] = $"{employee.FullName} marked as {status}.";
        return RedirectToAction(nameof(Index));
    }

    private async Task LoadScheduleDropdown()
    {
        ViewBag.Schedules = new SelectList(
            await _context.Schedules
                .Where(s => s.IsActive)
                .OrderByDescending(s => s.Date)
                .ThenByDescending(s => s.StartTime)
                .ToListAsync(),
            "Id",
            "Title");
    }
}
