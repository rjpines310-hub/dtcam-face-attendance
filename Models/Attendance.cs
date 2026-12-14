namespace FaceAttendanceSystem.Models;

public class Attendance
{
    public int Id { get; set; }

    public int EmployeeId { get; set; }

    public Employee? Employee { get; set; }

    public DateTime TimeRecorded { get; set; } = DateTime.Now;

    public string Status { get; set; } = string.Empty;

    public decimal ConfidenceScore { get; set; }

    public string? Subject { get; set; }
    public int ScheduleId { get; set; }

    public Schedule? Schedule { get; set; }

    // Where the check-in was made from (audit trail for geofence decisions).
    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    public double? LocationAccuracyMeters { get; set; }

    /// <summary>True when the face check-in passed the liveness challenge.</summary>
    public bool LivenessVerified { get; set; }
}
