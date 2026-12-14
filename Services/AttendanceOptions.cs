namespace FaceAttendanceSystem.Services;

/// <summary>
/// Configuration options for attendance status logic.
/// </summary>
public class AttendanceOptions
{
    public const string SectionName = "Attendance";

    /// <summary>
    /// Number of minutes after the scheduled start time during which a check-in
    /// is still considered "On Time" instead of "Late".
    /// </summary>
    public int LateGracePeriodMinutes { get; set; } = 15;

    /// <summary>
    /// Reject a check-in whose reported GPS accuracy is worse than this.
    /// </summary>
    public double MaxLocationAccuracyMeters { get; set; } = 100;

    /// <summary>
    /// How long a liveness challenge stays valid after it is issued.
    /// </summary>
    public int LivenessChallengeTtlSeconds { get; set; } = 60;
}
