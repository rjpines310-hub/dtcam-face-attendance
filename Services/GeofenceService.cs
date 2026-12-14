using FaceAttendanceSystem.Data;
using FaceAttendanceSystem.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FaceAttendanceSystem.Services;

public sealed record GeofenceResult(bool Passed, string? ErrorMessage, Location? Location = null, double DistanceMeters = 0)
{
    public static GeofenceResult Fail(string message) => new(false, message);
}

/// <summary>
/// Server-side geofence. Fails closed: a missing, invalid or imprecise
/// location is a failed check-in, never a skipped check.
/// </summary>
public class GeofenceService
{
    private readonly ApplicationDbContext _context;
    private readonly AttendanceOptions _options;

    public GeofenceService(ApplicationDbContext context, IOptions<AttendanceOptions> options)
    {
        _context = context;
        _options = options.Value;
    }

    public async Task<GeofenceResult> CheckAsync(double? latitude, double? longitude, double? accuracyMeters)
    {
        if (!latitude.HasValue || !longitude.HasValue || !accuracyMeters.HasValue)
            return GeofenceResult.Fail("Location is required to check in. Allow location access and try again.");

        var lat = latitude.Value;
        var lng = longitude.Value;
        var accuracy = accuracyMeters.Value;

        if (!double.IsFinite(lat) || !double.IsFinite(lng) || !double.IsFinite(accuracy) ||
            lat is < -90 or > 90 || lng is < -180 or > 180 ||
            (lat == 0 && lng == 0) || accuracy <= 0)
        {
            return GeofenceResult.Fail("The location sent by your device is invalid. Check-in rejected.");
        }

        if (accuracy > _options.MaxLocationAccuracyMeters)
        {
            return GeofenceResult.Fail(
                $"Your location is too imprecise (±{accuracy:F0} m, limit {_options.MaxLocationAccuracyMeters:F0} m). " +
                "Turn on precise location and try again.");
        }

        var locations = await _context.Locations.Where(l => l.IsActive).ToListAsync();
        if (locations.Count == 0)
            return GeofenceResult.Fail("No check-in locations are configured. Please contact the administrator.");

        var nearest = locations
            .Select(l => new { Location = l, Distance = DistanceMeters(lat, lng, l.Latitude, l.Longitude) })
            .OrderBy(x => x.Distance)
            .First();

        if (nearest.Distance > nearest.Location.RadiusMeters)
        {
            return GeofenceResult.Fail(
                $"You are outside the allowed check-in area ({nearest.Distance:F0} m from {nearest.Location.Name}, " +
                $"limit {nearest.Location.RadiusMeters} m).");
        }

        return new GeofenceResult(true, null, nearest.Location, nearest.Distance);
    }

    public static double DistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371000;
        var dLat = ToRadians(lat2 - lat1);
        var dLon = ToRadians(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(ToRadians(lat1)) * Math.Cos(ToRadians(lat2)) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return R * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    private static double ToRadians(double deg) => deg * Math.PI / 180.0;
}
