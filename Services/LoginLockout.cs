namespace FaceAttendanceSystem.Services;

/// <summary>
/// Per-account lockout: after <see cref="MaxFailedAttempts"/> wrong passwords
/// the account is locked for <see cref="LockoutDuration"/>.
/// </summary>
public static class LoginLockout
{
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    public static bool IsLocked(DateTime? lockoutEndUtc, out int minutesLeft)
    {
        minutesLeft = 0;
        if (lockoutEndUtc is not { } end || end <= DateTime.UtcNow)
            return false;

        minutesLeft = Math.Max(1, (int)Math.Ceiling((end - DateTime.UtcNow).TotalMinutes));
        return true;
    }

    /// <summary>Records a failed attempt; returns true if the account just got locked.</summary>
    public static bool RegisterFailure(ref int failedCount, ref DateTime? lockoutEndUtc)
    {
        failedCount++;
        if (failedCount < MaxFailedAttempts)
            return false;

        failedCount = 0;
        lockoutEndUtc = DateTime.UtcNow.Add(LockoutDuration);
        return true;
    }

    public static string LockedMessage(int minutesLeft) =>
        $"Too many failed sign-in attempts. This account is locked for {minutesLeft} more minute(s).";
}
