using GpsTracking.Models;

namespace GpsTracking.Services;

/// <summary>
/// Pure C# trip maths: Haversine distance, speeds, duration and idle time.
/// No I/O and no state, so it is trivially unit-testable.
/// </summary>
public sealed class TelemetryCalculator
{
    private const double EarthRadiusMeters = 6_371_008.8;

    /// <summary>A point counts as "idle" when its speed is below this value (km/h).</summary>
    public const double IdleThresholdKmh = 2.0;

    /// <summary>Great-circle distance between two lat/lon pairs, in metres.</summary>
    public static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        var phi1 = ToRadians(lat1);
        var phi2 = ToRadians(lat2);
        var dPhi = ToRadians(lat2 - lat1);
        var dLambda = ToRadians(lon2 - lon1);

        var a = Math.Sin(dPhi / 2) * Math.Sin(dPhi / 2) +
                Math.Cos(phi1) * Math.Cos(phi2) * Math.Sin(dLambda / 2) * Math.Sin(dLambda / 2);

        return 2 * EarthRadiusMeters * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>Initial compass bearing (0-360, clockwise from north) from point 1 to point 2.</summary>
    public static double BearingDegrees(double lat1, double lon1, double lat2, double lon2)
    {
        var phi1 = ToRadians(lat1);
        var phi2 = ToRadians(lat2);
        var dLambda = ToRadians(lon2 - lon1);

        var y = Math.Sin(dLambda) * Math.Cos(phi2);
        var x = Math.Cos(phi1) * Math.Sin(phi2) -
                Math.Sin(phi1) * Math.Cos(phi2) * Math.Cos(dLambda);

        return (ToDegrees(Math.Atan2(y, x)) + 360) % 360;
    }

    /// <summary>
    /// Computes metrics over the first <paramref name="count"/> points (all points when count is negative).
    /// Average speed is total distance divided by total elapsed time, so stops lower it.
    /// Idle time adds up the seconds between consecutive fixes where the later fix is slower than 2 km/h.
    /// </summary>
    public TelemetrySnapshot Compute(IReadOnlyList<GpsPointDto> points, int count = -1)
    {
        if (count < 0 || count > points.Count) count = points.Count;
        if (count == 0) return TelemetrySnapshot.Empty;

        double distanceMeters = 0;
        double idleSeconds = 0;
        double maxSpeed = points[0].SpeedKmh;

        for (var i = 1; i < count; i++)
        {
            var a = points[i - 1];
            var b = points[i];

            distanceMeters += HaversineMeters(a.Latitude, a.Longitude, b.Latitude, b.Longitude);

            if (b.SpeedKmh > maxSpeed) maxSpeed = b.SpeedKmh;

            if (b.SpeedKmh < IdleThresholdKmh)
            {
                var dt = (b.Timestamp - a.Timestamp).TotalSeconds;
                if (dt > 0) idleSeconds += dt;
            }
        }

        var elapsed = points[count - 1].Timestamp - points[0].Timestamp;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

        var distanceKm = distanceMeters / 1000.0;
        var avgSpeed = elapsed.TotalSeconds > 0 ? distanceKm / (elapsed.TotalSeconds / 3600.0) : 0;

        return new TelemetrySnapshot(
            TotalDistanceKm: distanceKm,
            CurrentSpeedKmh: points[count - 1].SpeedKmh,
            AverageSpeedKmh: avgSpeed,
            MaxSpeedKmh: maxSpeed,
            Elapsed: elapsed,
            IdleTime: TimeSpan.FromSeconds(idleSeconds),
            PointCount: count);
    }

    private static double ToRadians(double degrees) => degrees * Math.PI / 180.0;
    private static double ToDegrees(double radians) => radians * 180.0 / Math.PI;
}
