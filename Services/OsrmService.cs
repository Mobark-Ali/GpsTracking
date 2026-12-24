using System.Text.Json;
using GpsTracking.Models;

namespace GpsTracking.Services;

public sealed class OsrmException : Exception
{
    /// <summary>OSRM's own result code (for example "NoMatch"), or null for transport and parsing problems.</summary>
    public string? Code { get; }

    public OsrmException(string message, string? code = null) : base(message) => Code = code;
    public OsrmException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Client for the public OSRM demo server (https://router.project-osrm.org/).
/// - /route/v1/driving/  builds the road path the simulator drives along
/// - /match/v1/driving/  snaps a noisy GPS trace onto the road network
/// The demo server is for light use only (roughly 1 request per second, no heavy traffic).
///
/// Snap-to-road pipeline (the 1-second trace in SQLite is never modified):
///   1. FilterPoints  - drop fixes closer than 15 m to the previously kept fix (stops, drift clusters)
///   2. Chunk         - 40-point chunks with a 5-point overlap
///   3. match         - /match per chunk; TooBig responses trigger recursive splitting before raw fallback
///   4. Stitch        - cut each pair of neighbouring chunks at the middle of their overlap and join them
/// </summary>
public sealed class OsrmService(HttpClient http)
{
    /// <summary>Public OSRM demo server. Browser-side fetches need the absolute URL.</summary>
    public const string PublicBaseUrl = "https://router.project-osrm.org/";

    /// <summary>A fix closer than this to the previously kept fix is dropped before matching.</summary>
    public const double MinPointSpacingMeters = 15;

    public const int ChunkSize = 40;
    public const int ChunkOverlap = 5;

    /// <summary>Search radius around every fix, in metres.</summary>
    public const int MatchRadiusMeters = 25;

    private const int ChunkDelayMs = 250;                  // be polite to the demo server
    private const double MaxStitchDistanceMeters = 60;     // a cut vertex further than this from the cut point is not trusted

    // ---------------------------------------------------------------------
    // Route
    // ---------------------------------------------------------------------

    /// <summary>Absolute URL for the browser to fetch (the .NET side of this machine may not reach OSRM over TLS).</summary>
    public static string BuildRouteUrl(double startLng, double startLat, double endLng, double endLat) =>
        FormattableString.Invariant(
            $"{PublicBaseUrl}route/v1/driving/{startLng:F6},{startLat:F6};{endLng:F6},{endLat:F6}?overview=full&geometries=geojson&steps=false");

    public static RouteResult ParseRoute(string body)
    {
        using var doc = ParseJson(body);
        var root = doc.RootElement;
        EnsureOk(root);

        if (!root.TryGetProperty("routes", out var routes) || routes.GetArrayLength() == 0)
            throw new OsrmException("OSRM returned no route between those two points.", "NoRoute");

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

    /// <summary>
    /// Snaps a recorded trace to the road network.
    /// <paramref name="fetch"/> performs the HTTP GET and returns the response body whatever the HTTP status
    /// (OSRM puts errors such as NoMatch in a JSON body). Pass the browser-side fetch from the page; when it is
    /// null the typed HttpClient is used.
    /// A chunk that OSRM cannot match, or that fails on the network, is replaced by its raw filtered coordinates.
    /// </summary>
    public async Task<MatchResult> MatchAsync(
        IReadOnlyList<GpsPointDto> points,
        Func<string, CancellationToken, Task<string>>? fetch = null,
        CancellationToken ct = default)
    {
        fetch ??= GetBodyAsync;

        var filtered = FilterPoints(points);
        if (filtered.Count < 2)
        {
            throw new OsrmException(
                "Not enough movement to snap: after removing stationary points fewer than two fixes remain.");
        }

        var chunks = Chunk(filtered);
        var results = new List<ChunkMatch>(chunks.Count);

        for (var i = 0; i < chunks.Count; i++)
        {
            if (i > 0) await Task.Delay(ChunkDelayMs, ct);
            results.Add(await MatchChunkAsync(chunks[i], fetch, ct));
        }

        var stitched = Stitch(chunks, results);

        double distanceMeters = 0;
        foreach (var segment in stitched) distanceMeters += PolylineMeters(segment);

        var matched = results.Where(r => !r.Fallback).ToList();
        var matchedDistance = matched.Sum(r => r.Distance);
        var confidence = matchedDistance > 0
            ? matched.Sum(r => r.Confidence * r.Distance) / matchedDistance
            : 0;

        var fallbacks = results.Where(r => r.Fallback).ToList();

        return new MatchResult(
            stitched.Select(s => (IReadOnlyList<double[]>)s).ToList(),
            distanceMeters,
            confidence,
            points.Count,
            filtered.Count,
            chunks.Count,
            fallbacks.Count,
            fallbacks.Count > 0 ? fallbacks[0].Reason : null);
    }

    /// <summary>
    /// Removes stationary and drifting fixes. The first fix is always kept, then every fix that is at least
    /// <paramref name="minMeters"/> from the previously KEPT fix. The last fix is always kept.
    /// Fixes whose Unix-second timestamp does not increase are dropped too, because OSRM requires strictly
    /// increasing timestamps. The input list is not modified.
    /// </summary>
    public static List<GpsPointDto> FilterPoints(IReadOnlyList<GpsPointDto> points, double minMeters = MinPointSpacingMeters)
    {
        var kept = new List<GpsPointDto>();
        if (points.Count == 0) return kept;

        kept.Add(points[0]);

        for (var i = 1; i < points.Count - 1; i++)
        {
            var candidate = points[i];
            var previous = kept[^1];

            if (UnixSeconds(candidate.Timestamp) <= UnixSeconds(previous.Timestamp)) continue;

            var meters = TelemetryCalculator.HaversineMeters(
                previous.Latitude, previous.Longitude, candidate.Latitude, candidate.Longitude);

            if (meters >= minMeters) kept.Add(candidate);
        }

        if (points.Count > 1)
        {
            var last = points[^1];
            var lastSeconds = UnixSeconds(last.Timestamp);

            // If the final fix shares a second with the previous kept fix, it replaces that fix (never the first one).
            while (kept.Count > 1 && lastSeconds <= UnixSeconds(kept[^1].Timestamp))
                kept.RemoveAt(kept.Count - 1);

            if (lastSeconds > UnixSeconds(kept[^1].Timestamp)) kept.Add(last);
        }

        return kept;
    }

    /// <summary>Splits points into chunks of <see cref="ChunkSize"/> where neighbours share <see cref="ChunkOverlap"/> points.</summary>
    public static List<List<GpsPointDto>> Chunk(IReadOnlyList<GpsPointDto> points)
    {
        var chunks = new List<List<GpsPointDto>>();
        if (points.Count == 0) return chunks;

        var start = 0;
        while (true)
        {
            var end = Math.Min(start + ChunkSize, points.Count);
            var chunk = new List<GpsPointDto>(end - start);
            for (var i = start; i < end; i++) chunk.Add(points[i]);
            chunks.Add(chunk);

            if (end >= points.Count) break;
            start = end - ChunkOverlap;
        }

        return chunks;
    }

    /// <summary>Absolute /match URL for one chunk (timestamps in Unix seconds, 25 m radius per fix).</summary>
    public static string BuildMatchUrl(IReadOnlyList<GpsPointDto> chunk)
    {
        var coords = string.Join(';', chunk.Select(p =>
            FormattableString.Invariant($"{p.Longitude:F6},{p.Latitude:F6}")));
        var times = string.Join(';', chunk.Select(p => UnixSeconds(p.Timestamp)));
        var radiuses = string.Join(';', chunk.Select(_ => MatchRadiusMeters));

        return $"{PublicBaseUrl}match/v1/driving/{coords}?overview=full&geometries=geojson&tidy=true" +
               $"&timestamps={times}&radiuses={radiuses}";
    }

    private async Task<ChunkMatch> MatchChunkAsync(
        List<GpsPointDto> chunk,
        Func<string, CancellationToken, Task<string>> fetch,
        CancellationToken ct)
    {
        var url = BuildMatchUrl(chunk);
        var reason = "unknown error";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var body = await fetch(url, ct);
                return ParseChunk(body);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                reason = ex.Message.Length > 140 ? ex.Message[..140] + "…" : ex.Message;

                // TooBig is recoverable: the server's configured trace limit may be lower
                // than our normal chunk size. Split the trace and retry the smaller pieces.
                if (ex is OsrmException { Code: "TooBig" } && chunk.Count > 10)
                    return await SplitAndMatchAsync(chunk, fetch, ct);

                // Other OSRM matching errors (NoMatch, NoSegment, ...) are definitive.
                // Network and unreadable-response failures get one more try.
                var definitive = ex is OsrmException { Code: not null };
                if (definitive || attempt == 1) break;

                await Task.Delay(1000, ct);
            }
        }

        return Fallback(chunk, reason);
    }



    /// <summary>
    /// Recovers from OSRM's TooBig response by splitting a chunk into two smaller traces.
    /// A few shared fixes preserve continuity and give each half enough context for map matching.
    /// </summary>
    private async Task<ChunkMatch> SplitAndMatchAsync(
        List<GpsPointDto> chunk,
        Func<string, CancellationToken, Task<string>> fetch,
        CancellationToken ct)
    {
        var middle = chunk.Count / 2;
        var leftEnd = Math.Min(chunk.Count, middle + ChunkOverlap / 2 + 1);
        var rightStart = Math.Max(0, middle - ChunkOverlap / 2);

        // Keep the normal five-point overlap so the existing stitcher can join
        // both geometries at the same shared midpoint.
        if (chunk.Count <= 10 || leftEnd >= chunk.Count || rightStart <= 0)
            return Fallback(chunk, "OSRM's trace-coordinate limit is too small to split this chunk further.");

        var left = chunk.Take(leftEnd).ToList();
        var right = chunk.Skip(rightStart).ToList();

        var leftMatch = await MatchChunkAsync(left, fetch, ct);
        await Task.Delay(ChunkDelayMs, ct);
        var rightMatch = await MatchChunkAsync(right, fetch, ct);

        var segments = Stitch(
            new List<List<GpsPointDto>> { left, right },
            new List<ChunkMatch> { leftMatch, rightMatch });

        var distance = leftMatch.Distance + rightMatch.Distance;
        var confidence = distance > 0
            ? ((leftMatch.Confidence * leftMatch.Distance) +
               (rightMatch.Confidence * rightMatch.Distance)) / distance
            : 0;

        var combined = new ChunkMatch
        {
            Fallback = leftMatch.Fallback || rightMatch.Fallback,
            Reason = leftMatch.Reason ?? rightMatch.Reason,
            Distance = distance,
            Confidence = confidence
        };
        combined.Segments.AddRange(segments);
        return combined;
    }

    private static ChunkMatch Fallback(List<GpsPointDto> chunk, string reason)
    {
        var result = new ChunkMatch { Fallback = true, Reason = reason };
        result.Segments.Add(chunk.Select(p => new[] { p.Longitude, p.Latitude }).ToList());
        return result;
    }

    private static ChunkMatch ParseChunk(string body)
    {
        using var doc = ParseJson(body);
        var root = doc.RootElement;
        EnsureOk(root);

        if (!root.TryGetProperty("matchings", out var matchings) || matchings.GetArrayLength() == 0)
            throw new OsrmException("OSRM returned no matchings.", "NoMatch");

        var result = new ChunkMatch();
        double weightedConfidence = 0;

        foreach (var m in matchings.EnumerateArray())
        {
            var segment = ReadCoordinates(m.GetProperty("geometry").GetProperty("coordinates"));
            if (segment.Count < 2) continue;

            var distance = m.GetProperty("distance").GetDouble();
            var confidence = m.TryGetProperty("confidence", out var c) ? c.GetDouble() : 0;

            result.Segments.Add(segment);
            result.Distance += distance;
            weightedConfidence += confidence * distance;
        }

        if (result.Segments.Count == 0)
            throw new OsrmException("OSRM returned an empty matching.", "NoMatch");

        result.Confidence = result.Distance > 0 ? weightedConfidence / result.Distance : 0;
        return result;
    }

    // ---------------------------------------------------------------------
    // Stitching
    // ---------------------------------------------------------------------

    /// <summary>
    /// Joins per-chunk geometries. Neighbouring chunks both cover their shared overlap points, so each pair is cut
    /// at the middle overlap point: the earlier chunk keeps its geometry up to the vertex nearest that point, the
    /// later chunk keeps its geometry from the vertex nearest that point. The cut sits well away from both chunks'
    /// ends, where map matching is least reliable. If a chunk has no vertex near the cut point the chunks are left
    /// as separate segments rather than guessing.
    /// </summary>
    private static List<List<double[]>> Stitch(List<List<GpsPointDto>> chunks, List<ChunkMatch> results)
    {
        var output = new List<List<double[]>>();
        var cutIndex = ChunkOverlap / 2;
        var previousEndTrimmed = false;

        for (var i = 0; i < results.Count; i++)
        {
            var segments = results[i].Segments.Select(s => new List<double[]>(s)).ToList();
            if (segments.Count == 0)
            {
                previousEndTrimmed = false;
                continue;
            }

            var startTrimmed = i > 0 && TrimStart(segments[0], chunks[i][cutIndex]);
            var endTrimmed = i < results.Count - 1 && TrimEnd(segments[^1], chunks[i + 1][cutIndex]);

            if (startTrimmed && previousEndTrimmed && output.Count > 0)
            {
                output[^1].AddRange(segments[0]);
                segments.RemoveAt(0);
            }

            output.AddRange(segments);
            previousEndTrimmed = endTrimmed;
        }

        return output;
    }

    /// <summary>Drops the part of the segment before the vertex nearest to the cut point (searching the first half only).</summary>
    private static bool TrimStart(List<double[]> segment, GpsPointDto cut)
    {
        var index = NearestVertex(segment, cut, 0, (segment.Count + 1) / 2);
        if (index < 0) return false;

        segment.RemoveRange(0, index);
        return true;
    }

    /// <summary>Drops the part of the segment after the vertex nearest to the cut point (searching the second half only).</summary>
    private static bool TrimEnd(List<double[]> segment, GpsPointDto cut)
    {
        var index = NearestVertex(segment, cut, segment.Count / 2, segment.Count);
        if (index < 0) return false;

        segment.RemoveRange(index + 1, segment.Count - index - 1);
        return true;
    }

    /// <summary>Index of the vertex in [from, to) nearest to the cut point, or -1 when none is within the trust distance.</summary>
    private static int NearestVertex(List<double[]> segment, GpsPointDto cut, int from, int to)
    {
        var best = -1;
        var bestMeters = double.MaxValue;

        for (var i = from; i < to; i++)
        {
            var meters = TelemetryCalculator.HaversineMeters(cut.Latitude, cut.Longitude, segment[i][1], segment[i][0]);
            if (meters < bestMeters)
            {
                bestMeters = meters;
                best = i;
            }
        }

        return bestMeters <= MaxStitchDistanceMeters ? best : -1;
    }

    private static double PolylineMeters(List<double[]> line)
    {
        double meters = 0;
        for (var i = 1; i < line.Count; i++)
        {
            meters += TelemetryCalculator.HaversineMeters(line[i - 1][1], line[i - 1][0], line[i][1], line[i][0]);
        }
        return meters;
    }

    private sealed class ChunkMatch
    {
        public List<List<double[]>> Segments { get; } = new();
        public double Distance { get; set; }
        public double Confidence { get; set; }
        public bool Fallback { get; init; }
        public string? Reason { get; init; }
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
    private static JsonDocument ParseJson(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new OsrmException("OSRM answered with an unreadable response (rate limited or down?).");
        }
    }

    private static void EnsureOk(JsonElement root)
    {
        var code = root.TryGetProperty("code", out var c) ? c.GetString() : null;
        if (code == "Ok") return;

        var message = root.TryGetProperty("message", out var m) ? m.GetString() : null;
        throw new OsrmException(
            string.IsNullOrWhiteSpace(message) ? $"OSRM error: {code ?? "unknown"}." : $"OSRM error ({code}): {message}",
            code ?? "Unknown");
    }
}