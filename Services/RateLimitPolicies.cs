namespace FaceAttendanceSystem.Services;

/// <summary>Names of the per-IP rate-limit policies configured in Program.cs.</summary>
public static class RateLimitPolicies
{
    /// <summary>Login and password-change POSTs: 10 per minute per IP.</summary>
    public const string Login = "login";

    /// <summary>Liveness challenge + face check-in: 30 per minute per IP.</summary>
    public const string CheckIn = "checkin";
}
