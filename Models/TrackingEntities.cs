namespace GpsTracking.Models;

// ---------------------------------------------------------------------------
// EF Core entities (stored in tracking.db)
// ---------------------------------------------------------------------------

public class TrackingSession
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public List<GpsPoint> Points { get; set; } = new();
}

public class GpsPoint
{
    public long Id { get; set; }
    public int TrackingSessionId { get; set; }
    public TrackingSession? TrackingSession { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public double SpeedKmh { get; set; }
    public double Heading { get; set; }
    public DateTime Timestamp { get; set; }
}

// ---------------------------------------------------------------------------
// DTOs (sent over SignalR and used by the UI)
// ---------------------------------------------------------------------------

/// <summary>One GPS fix. Timestamp is always UTC.</summary>
public record GpsPointDto(
    int SessionId,
    double Latitude,
    double Longitude,
    double SpeedKmh,
    double Heading,
    DateTime Timestamp);

public record SessionSummaryDto(
    int Id,
    string Name,
    DateTime StartedAt,
    DateTime? EndedAt,
    int PointCount);

/// <summary>Running trip metrics computed by <c>TelemetryCalculator</c>.</summary>
public record TelemetrySnapshot(
    double TotalDistanceKm,
    double CurrentSpeedKmh,
    double AverageSpeedKmh,
    double MaxSpeedKmh,
    TimeSpan Elapsed,
    TimeSpan IdleTime,
    int PointCount)
{
    public static readonly TelemetrySnapshot Empty = new(0, 0, 0, 0, TimeSpan.Zero, TimeSpan.Zero, 0);
}

/// <summary>A driving route from OSRM. Coordinates are [longitude, latitude] pairs.</summary>
public record RouteResult(
    IReadOnlyList<double[]> Coordinates,
    double DistanceMeters,
    double DurationSeconds);

/// <summary>
/// A map-matched (snapped) track. Each segment is a list of [longitude, latitude] pairs.
/// Chunks that OSRM could not match are drawn from their raw filtered points and counted in FallbackChunks.
/// </summary>
public record MatchResult(
    IReadOnlyList<IReadOnlyList<double[]>> Segments,
    double DistanceMeters,
    double Confidence,
    int InputPoints,
    int FilteredPoints,
    int Chunks,
    int FallbackChunks,
    string? FallbackReason);