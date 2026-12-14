namespace FaceAttendanceSystem.ViewModels;

/// <summary>
/// Body of a face check-in POST (/Employee/Recognize, /Attendance/Recognize).
/// </summary>
public class RecognizeRequest
{
    /// <summary>Id returned by the LivenessChallenge endpoint. Single use.</summary>
    public string? ChallengeId { get; set; }

    /// <summary>JPEG data URLs captured while the user followed the challenge, oldest first.</summary>
    public List<string>? Frames { get; set; }

    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    /// <summary>GeolocationCoordinates.accuracy, in meters.</summary>
    public double? Accuracy { get; set; }
}
