using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace FaceAttendanceSystem.Services;

public sealed record LivenessChallenge(string Id, string Direction, int ExpiresInSeconds);

/// <summary>
/// Issues single-use, short-lived head-turn challenges. The direction is
/// chosen by the server at random, so a pre-recorded clip only passes if it
/// happens to turn the right way inside the time window.
/// </summary>
public class LivenessChallengeService
{
    private const string IdKey = "Liveness.Id";
    private const string DirectionKey = "Liveness.Direction";
    private const string ExpiresKey = "Liveness.ExpiresUtcTicks";

    private readonly AttendanceOptions _options;

    public LivenessChallengeService(IOptions<AttendanceOptions> options)
    {
        _options = options.Value;
    }

    public LivenessChallenge Issue(ISession session)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var direction = RandomNumberGenerator.GetInt32(2) == 0 ? "left" : "right";
        var ttl = Math.Max(10, _options.LivenessChallengeTtlSeconds);

        session.SetString(IdKey, id);
        session.SetString(DirectionKey, direction);
        session.SetString(ExpiresKey, DateTime.UtcNow.AddSeconds(ttl).Ticks.ToString());

        return new LivenessChallenge(id, direction, ttl);
    }

    /// <summary>
    /// Returns the challenge direction if <paramref name="challengeId"/> is the
    /// current, unexpired challenge. The challenge is removed either way, so
    /// it can never be reused.
    /// </summary>
    public string? Consume(ISession session, string? challengeId)
    {
        var storedId = session.GetString(IdKey);
        var direction = session.GetString(DirectionKey);
        var expires = session.GetString(ExpiresKey);

        session.Remove(IdKey);
        session.Remove(DirectionKey);
        session.Remove(ExpiresKey);

        if (string.IsNullOrEmpty(challengeId) || string.IsNullOrEmpty(storedId) || direction == null)
            return null;

        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(storedId),
                Encoding.ASCII.GetBytes(challengeId)))
            return null;

        if (!long.TryParse(expires, out var ticks) || DateTime.UtcNow.Ticks > ticks)
            return null;

        return direction;
    }
}
