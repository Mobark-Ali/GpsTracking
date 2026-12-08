using GpsTracking.Models;

namespace GpsTracking.Services;

/// <summary>
/// Drives a virtual vehicle along an OSRM route and produces one realistic GPS fix per call to <see cref="Next"/>
/// (the Tracker page calls it once per second).
///
/// Realism features:
///   - smooth acceleration and braking (no instant speed changes)
///   - cruising speed that wanders between roughly 22 and 54 km/h
///   - "traffic light" stops of 5-10 s at random intervals (speed 0 km/h)
///   - random GPS drift of +/-0.00008 degrees on both axes
///   - heading from the current road segment, plus a little noise
/// </summary>
public sealed class TripSimulator
{
    private const double MaxAccel = 2.2;        // m/s per second
    private const double MaxDecel = 3.0;        // m/s per second
    private const double JitterDegrees = 0.00008;

    private readonly double[][] _path;          // [lng, lat] pairs from OSRM
    private readonly double[] _cumulative;      // metres from the start to each path vertex
    private readonly double _total;
    private readonly Random _rng;

    private int _segment;
    private double _distance;                   // metres travelled
    private double _speed;                      // m/s
    private double _cruise = 11;                // preferred speed, m/s (about 40 km/h)
    private double _nextStopAt;                 // distance at which the next "traffic light" sits
    private int _stopTicks;
    private bool _stopped;
    private bool _braking;
    private bool _started;
    private double _heading;

    public bool Finished { get; private set; }
    public double TotalMeters => _total;

    public TripSimulator(IReadOnlyList<double[]> routeLngLat, int? seed = null)
    {
        if (routeLngLat.Count < 2)
            throw new ArgumentException("A route needs at least two points.", nameof(routeLngLat));

        _path = routeLngLat.ToArray();
        _cumulative = new double[_path.Length];
        for (var i = 1; i < _path.Length; i++)
        {
            _cumulative[i] = _cumulative[i - 1] + TelemetryCalculator.HaversineMeters(
                _path[i - 1][1], _path[i - 1][0], _path[i][1], _path[i][0]);
        }

        _total = _cumulative[^1];
        _rng = seed is null ? new Random() : new Random(seed.Value);
        _nextStopAt = _rng.Next(350, 800);
        _heading = TelemetryCalculator.BearingDegrees(_path[0][1], _path[0][0], _path[1][1], _path[1][0]);
    }

    /// <summary>Advances the simulation by one second and returns the resulting GPS fix.</summary>
    public GpsPointDto Next(int sessionId, DateTime utcNow)
    {
        if (!_started)
        {
            _started = true;            // first fix: vehicle at rest on the start point
        }
        else if (!Finished)
        {
            Step();
        }

        return BuildPoint(sessionId, utcNow);
    }

    private void Step()
    {
        var remaining = _total - _distance;
        var brakeDistance = _speed * _speed / (2 * MaxDecel) + 4;
        double desired;

        if (_stopped)
        {
            desired = 0;
            if (--_stopTicks <= 0)
            {
                _stopped = false;
                _nextStopAt = _distance + _rng.Next(450, 1100);
            }
        }
        else
        {
            _cruise = Math.Clamp(_cruise + (_rng.NextDouble() - 0.5) * 1.6, 6, 15);
            desired = _cruise;

            // Start braking once we are inside the braking distance of the next "traffic light".
            if (!_braking && _distance + brakeDistance >= _nextStopAt && remaining > 120)
                _braking = true;

            if (_braking)
            {
                desired = 0;
                if (_speed < 0.5)
                {
                    _braking = false;
                    _stopped = true;
                    _stopTicks = _rng.Next(5, 11);
                    _speed = 0;
                }
            }

            // Ease into the destination instead of stopping dead.
            if (remaining < 60)
                desired = Math.Min(desired, Math.Max(1.5, remaining * 0.3));
        }

        var previousSpeed = _speed;
        var delta = Math.Clamp(desired - _speed, -MaxDecel, MaxAccel);
        _speed = Math.Max(0, _speed + delta);

        // Trapezoid rule: average of old and new speed over the one-second tick.
        _distance = Math.Min(_total, _distance + (previousSpeed + _speed) / 2.0);

        if (_total - _distance <= 2.5)
        {
            _distance = _total;
            _speed = 0;
            Finished = true;
        }
    }

    private GpsPointDto BuildPoint(int sessionId, DateTime utcNow)
    {
        // Advance to the path segment that contains the current distance.
        while (_segment < _path.Length - 2 && _cumulative[_segment + 1] < _distance)
            _segment++;

        var a = _path[_segment];
        var b = _path[_segment + 1];
        var segmentLength = _cumulative[_segment + 1] - _cumulative[_segment];
        var f = segmentLength > 0 ? Math.Clamp((_distance - _cumulative[_segment]) / segmentLength, 0, 1) : 0;

        var lng = a[0] + (b[0] - a[0]) * f;
        var lat = a[1] + (b[1] - a[1]) * f;

        if (_speed > 0.3 && segmentLength > 0.5)
            _heading = TelemetryCalculator.BearingDegrees(a[1], a[0], b[1], b[0]);

        // Receiver noise: drift the reported position, and wobble speed/heading a little.
        lat += (_rng.NextDouble() * 2 - 1) * JitterDegrees;
        lng += (_rng.NextDouble() * 2 - 1) * JitterDegrees;

        var speedKmh = _stopped || _speed < 0.2
            ? 0
            : Math.Max(0, _speed * 3.6 + (_rng.NextDouble() - 0.5) * 1.2);

        var heading = (_heading + (_rng.NextDouble() - 0.5) * 4 + 360) % 360;

        return new GpsPointDto(
            sessionId,
            Math.Round(lat, 7),
            Math.Round(lng, 7),
            Math.Round(speedKmh, 1),
            Math.Round(heading, 1),
            utcNow);
    }
}
