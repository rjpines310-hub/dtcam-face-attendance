using FaceAttendanceSystem.Data;
using FaceAttendanceSystem.Models;
using FaceAttendanceSystem.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendanceSystem.Services;

public sealed class CheckInOutcome
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public int? EmployeeId { get; init; }
    public string? EmployeeName { get; init; }
    public double Confidence { get; init; }
    public string? Status { get; init; }
    public string? Schedule { get; init; }

    public static CheckInOutcome Fail(string message) => new() { Success = false, Message = message };
}

/// <summary>
/// The single face check-in pipeline shared by the employee portal and the
/// admin kiosk, so the security checks cannot drift apart between copies.
/// Order: liveness challenge -> geofence -> frames -> liveness + identity
/// -> schedule -> duplicate -> save. Every check fails closed.
/// </summary>
public class CheckInService
{
    public const int MinFrames = 4;
    public const int MaxFrames = 15;
    private const int MaxFrameBytes = 2 * 1024 * 1024;

    private readonly ApplicationDbContext _context;
    private readonly AttendanceService _attendanceService;
    private readonly FaceRecognitionService _faceRecognitionService;
    private readonly GeofenceService _geofenceService;
    private readonly LivenessChallengeService _challengeService;

    public CheckInService(
        ApplicationDbContext context,
        AttendanceService attendanceService,
        FaceRecognitionService faceRecognitionService,
        GeofenceService geofenceService,
        LivenessChallengeService challengeService)
    {
        _context = context;
        _attendanceService = attendanceService;
        _faceRecognitionService = faceRecognitionService;
        _geofenceService = geofenceService;
        _challengeService = challengeService;
    }

    /// <param name="requiredEmployeeId">
    /// Employee portal: the signed-in employee; only their face may match.
    /// Admin kiosk: null; any active employee may be recognized.
    /// </param>
    public async Task<CheckInOutcome> ProcessAsync(RecognizeRequest? request, ISession session, int? requiredEmployeeId)
    {
        if (request == null)
            return CheckInOutcome.Fail("No data received.");

        // 1. Liveness challenge: must be the one we issued, unexpired, unused.
        var direction = _challengeService.Consume(session, request.ChallengeId);
        if (direction == null)
            return CheckInOutcome.Fail("The liveness check expired. Please try again.");

        // 2. Geofence: required, server-side.
        var geofence = await _geofenceService.CheckAsync(request.Latitude, request.Longitude, request.Accuracy);
        if (!geofence.Passed)
            return CheckInOutcome.Fail(geofence.ErrorMessage!);

        // 3. Frames.
        var frames = DecodeFrames(request.Frames, out var frameError);
        if (frames == null)
            return CheckInOutcome.Fail(frameError!);

        // 4. Liveness + identity.
        var candidatesQuery = _context.Employees
            .Where(e => e.IsActive && e.FaceEncoding != null && e.FaceEncoding != "");
        if (requiredEmployeeId.HasValue)
            candidatesQuery = candidatesQuery.Where(e => e.Id == requiredEmployeeId.Value);

        var candidates = await candidatesQuery.ToListAsync();
        if (candidates.Count == 0)
        {
            return CheckInOutcome.Fail(requiredEmployeeId.HasValue
                ? "Face not registered."
                : "No registered faces found.");
        }

        var result = await _faceRecognitionService.RecognizeLiveAsync(frames, direction, candidates);
        if (!result.IsRecognized || !result.LivenessPassed || result.EmployeeId == null)
            return CheckInOutcome.Fail(result.ErrorMessage ?? "Face not recognized. Please try again.");

        if (requiredEmployeeId.HasValue && result.EmployeeId.Value != requiredEmployeeId.Value)
            return CheckInOutcome.Fail("Face does not match your account.");

        var employee = candidates.FirstOrDefault(e => e.Id == result.EmployeeId.Value);
        if (employee == null)
            return CheckInOutcome.Fail("Recognized face not found in system.");

        // 5. Schedule.
        var schedule = await FindClosestScheduleAsync(employee.Id);
        if (schedule == null)
            return CheckInOutcome.Fail("No active schedule found for today.");

        var now = DateTime.Now;
        if (now > schedule.Date.Date + schedule.EndTime)
            return CheckInOutcome.Fail("Check-in time has passed. Marked absent.");

        // 6. Duplicate.
        var alreadyRecorded = await _context.Attendances.AnyAsync(a =>
            a.EmployeeId == employee.Id && a.ScheduleId == schedule.Id);
        if (alreadyRecorded)
            return CheckInOutcome.Fail("Attendance Recorded");

        // 7. Save, with the location kept for audit.
        var status = _attendanceService.DetermineStatus(now, schedule.StartDateTime, schedule.LateGracePeriodMinutes);

        _context.Attendances.Add(new Attendance
        {
            EmployeeId = employee.Id,
            ScheduleId = schedule.Id,
            TimeRecorded = now,
            Status = status,
            Subject = schedule.Title,
            ConfidenceScore = (decimal)result.Confidence,
            Latitude = request.Latitude,
            Longitude = request.Longitude,
            LocationAccuracyMeters = request.Accuracy,
            LivenessVerified = true
        });
        await _context.SaveChangesAsync();

        await _attendanceService.RecalculateAllEmployeesAsync(_context);

        return new CheckInOutcome
        {
            Success = true,
            EmployeeId = employee.Id,
            EmployeeName = employee.FullName,
            Confidence = result.Confidence,
            Status = status,
            Schedule = schedule.Title,
            Message = $"{employee.FullName} marked as {status} for {schedule.Title}."
        };
    }

    private static List<byte[]>? DecodeFrames(List<string>? dataUrls, out string? error)
    {
        error = null;
        if (dataUrls == null || dataUrls.Count < MinFrames || dataUrls.Count > MaxFrames)
        {
            error = "Incomplete camera capture. Please follow the on-screen instruction and try again.";
            return null;
        }

        var frames = new List<byte[]>(dataUrls.Count);
        foreach (var dataUrl in dataUrls)
        {
            var comma = dataUrl?.IndexOf(',') ?? -1;
            if (dataUrl == null || comma < 0 || !dataUrl.StartsWith("data:image/", StringComparison.Ordinal))
            {
                error = "Invalid image received.";
                return null;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
            }
            catch (FormatException)
            {
                error = "Invalid image received.";
                return null;
            }

            if (bytes.Length == 0 || bytes.Length > MaxFrameBytes)
            {
                error = "Image too large.";
                return null;
            }

            frames.Add(bytes);
        }

        return frames;
    }

    private async Task<Schedule?> FindClosestScheduleAsync(int employeeId)
    {
        var now = DateTime.Now;
        var today = now.Date;

        var schedules = await _context.ScheduleEmployeeAssignments
            .Include(a => a.Schedule)
            .Where(a => a.EmployeeId == employeeId && a.Schedule.IsActive)
            .Select(a => a.Schedule)
            .Where(s => s.Date.Date == today)
            .ToListAsync();

        if (!schedules.Any())
            return null;

        var inProgress = schedules.FirstOrDefault(s => now.TimeOfDay >= s.StartTime && now.TimeOfDay <= s.EndTime);
        if (inProgress != null)
            return inProgress;

        var upcoming = schedules.Where(s => s.StartTime > now.TimeOfDay).OrderBy(s => s.StartTime).FirstOrDefault();
        if (upcoming != null)
            return upcoming;

        return schedules.Where(s => s.StartTime < now.TimeOfDay).OrderByDescending(s => s.StartTime).FirstOrDefault();
    }
}
