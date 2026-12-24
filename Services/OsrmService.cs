using System.Globalization;
using System.Text.Json;
using GpsTracking.Models;

namespace GpsTracking.Services;

public sealed class OsrmException : Exception
{
    public OsrmException(string message) : base(message) { }
    public OsrmException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Typed HttpClient for the public OSRM demo server (https://router.project-osrm.org/).
/// - /route/v1/driving/  builds the road path the simulator drives along
/// - /match/v1/driving/  snaps a noisy GPS trace onto the road network
/// The demo server is for light use only (roughly 1 request per second, no heavy traffic).
/// </summary>
public sealed class OsrmService(HttpClient http)
{
    /// <summary>Public OSRM demo server. Browser-side fetches need the absolute URL.</summary>
    public const string PublicBaseUrl = "https://router.project-osrm.org/";

    // ---------------------------------------------------------------------
    // Route
    // ---------------------------------------------------------------------

    /// <summary>Absolute URL for the browser to fetch (the .NET side of this machine may not reach OSRM over TLS).</summary>
    public static string BuildRouteUrl(double startLng, double startLat, double endLng, double endLat) =>
        FormattableString.Invariant(
            $"{PublicBaseUrl}route/v1/driving/{startLng:F6},{startLat:F6};{endLng:F6},{endLat:F6}?overview=full&geometries=geojson&steps=false");

    public static RouteResult ParseRoute(string body)
    {
        using var doc = ParseJson(body, 200);
        var root = doc.RootElement;
        EnsureOk(root);

        if (!root.TryGetProperty("routes", out var routes) || routes.GetArrayLength() == 0)
            throw new OsrmException("OSRM returned no route between those two points.");

        var route = routes[0];
        var coords = ReadCoordinates(route.GetProperty("geometry").GetProperty("coordinates"));

        return new RouteResult(
            coords,
            route.GetProperty("distance").GetDouble(),
            route.GetProperty("duration").GetDouble());
    }

    /// <summary>Server-side alternative: fetches through the typed HttpClient.</summary>
    public async Task<RouteResult> GetRouteAsync(
        double startLng, double startLat, double endLng, double endLat,
        CancellationToken ct = default)
    {
        var url = BuildRouteUrl(startLng, startLat, endLng, endLat);
        return ParseRoute(await GetBodyAsync(url, ct));
    }

    // ---------------------------------------------------------------------
    // Map matching / snap-to-road
    // ---------------------------------------------------------------------

    /// <summary>Builds the absolute /match URL for at most <paramref name="maxPoints"/> sampled fixes.</summary>
    public static string BuildMatchUrl(IReadOnlyList<GpsPointDto> points, out int sampledPoints, int maxPoints = 100)
    {
        var sample = Sample(points, maxPoints);
        sampledPoints = sample.Count;
        if (sample.Count < 2)
            throw new OsrmException("At least two GPS points with different timestamps are needed to snap to the road.");

        var coords = string.Join(';', sample.Select(p =>
            FormattableString.Invariant($"{p.Longitude:F6},{p.Latitude:F6}")));
        var times = string.Join(';', sample.Select(p => UnixSeconds(p.Timestamp)));

        // Search radius (metres) around each fix. Our jitter is about 10 m, a phone is usually under 25 m.
        var radiuses = string.Join(';', sample.Select(_ => "25"));

        return $"{PublicBaseUrl}match/v1/driving/{coords}?overview=full&geometries=geojson" +
               $"&timestamps={times}&radiuses={radiuses}&gaps=ignore&tidy=true";
    }

    public static MatchResult ParseMatch(string body, int sampledPoints)
    {
        using var doc = ParseJson(body, 200);
        var root = doc.RootElement;
        EnsureOk(root);

        if (!root.TryGetProperty("matchings", out var matchings) || matchings.GetArrayLength() == 0)
            throw new OsrmException("OSRM could not match this trace to the road network.");

        var segments = new List<IReadOnlyList<double[]>>();
        double totalDistance = 0;
        double weightedConfidence = 0;

        foreach (var m in matchings.EnumerateArray())
        {
            var segment = ReadCoordinates(m.GetProperty("geometry").GetProperty("coordinates"));
            if (segment.Count < 2) continue;

            var distance = m.GetProperty("distance").GetDouble();
            var confidence = m.TryGetProperty("confidence", out var c) ? c.GetDouble() : 0;

            segments.Add(segment);
            totalDistance += distance;
            weightedConfidence += confidence * distance;
        }

        if (segments.Count == 0)
            throw new OsrmException("OSRM returned an empty match.");

        var avgConfidence = totalDistance > 0 ? weightedConfidence / totalDistance : 0;
        return new MatchResult(segments, totalDistance, avgConfidence, sampledPoints);
    }

    /// <summary>Server-side alternative: fetches through the typed HttpClient.</summary>
    public async Task<MatchResult> MatchAsync(
        IReadOnlyList<GpsPointDto> points,
        int maxPoints = 100,
        CancellationToken ct = default)
    {
        var url = BuildMatchUrl(points, out var sampled, maxPoints);
        return ParseMatch(await GetBodyAsync(url, ct), sampled);
    }

    /// <summary>
    /// Evenly thins the trace to at most <paramref name="maxPoints"/> fixes (keeping the first and last)
    /// and drops fixes whose Unix-second timestamp does not strictly increase, which OSRM requires.
    /// </summary>
    private static List<GpsPointDto> Sample(IReadOnlyList<GpsPointDto> points, int maxPoints)
    {
        var picked = new List<GpsPointDto>();
        if (points.Count == 0) return picked;

        IEnumerable<GpsPointDto> source;
        if (points.Count <= maxPoints)
        {
            source = points;
        }
        else
        {
            var step = (points.Count - 1) / (double)(maxPoints - 1);
            var list = new List<GpsPointDto>(maxPoints);
            var lastIndex = -1;
            for (var i = 0; i < maxPoints; i++)
            {
                var index = (int)Math.Round(i * step);
                if (index == lastIndex) continue;
                list.Add(points[index]);
                lastIndex = index;
            }
            source = list;
        }

        long lastSeconds = long.MinValue;
        foreach (var p in source)
        {
            var seconds = UnixSeconds(p.Timestamp);
            if (seconds <= lastSeconds) continue;
            picked.Add(p);
            lastSeconds = seconds;
        }

        return picked;
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static long UnixSeconds(DateTime timestamp) =>
        new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)).ToUnixTimeSeconds();

    private static List<double[]> ReadCoordinates(JsonElement coordinates)
    {
        var list = new List<double[]>(coordinates.GetArrayLength());
        foreach (var pair in coordinates.EnumerateArray())
        {
            list.Add(new[] { pair[0].GetDouble(), pair[1].GetDouble() });
        }
        return list;
    }

    private async Task<string> GetBodyAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, ct);
            return await response.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            throw new OsrmException("Could not reach the OSRM server from .NET. Check your internet connection.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new OsrmException("The OSRM server took too long to answer. Try again in a moment.", ex);
        }
    }

    /// <summary>OSRM sends a JSON error body with HTTP 400 for things like NoMatch, so callers parse before judging status.</summary>
    private static JsonDocument ParseJson(string body, int statusHint)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new OsrmException("OSRM answered with an unreadable response.");
        }
    }

    private static void EnsureOk(JsonElement root)
    {
        var code = root.TryGetProperty("code", out var c) ? c.GetString() : null;
        if (code == "Ok") return;

        var message = root.TryGetProperty("message", out var m) ? m.GetString() : null;
        throw new OsrmException(string.IsNullOrWhiteSpace(message)
            ? $"OSRM error: {code ?? "unknown"}."
            : $"OSRM error ({code}): {message}");
    }
}
