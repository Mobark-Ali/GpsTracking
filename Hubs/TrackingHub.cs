using GpsTracking.Data;
using GpsTracking.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace GpsTracking.Hubs;

/// <summary>
/// Tracker clients call StartSession / SendPoint / EndSession.
/// Every call is persisted to SQLite and then broadcast to all connected clients
/// (the Monitor pages listen for SessionStarted, ReceivePoint and SessionEnded).
/// </summary>
public class TrackingHub(IDbContextFactory<TrackingDbContext> dbFactory, ILogger<TrackingHub> logger) : Hub
{
    public async Task<int> StartSession(string name)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var session = new TrackingSession
        {
            Name = string.IsNullOrWhiteSpace(name) ? $"Trip {DateTime.Now:yyyy-MM-dd HH:mm}" : name.Trim(),
            StartedAt = DateTime.UtcNow
        };

        db.Sessions.Add(session);
        await db.SaveChangesAsync();

        logger.LogInformation("Session {Id} started: {Name}", session.Id, session.Name);

        await Clients.All.SendAsync("SessionStarted",
            new SessionSummaryDto(session.Id, session.Name, session.StartedAt, null, 0));

        return session.Id;
    }

    public async Task SendPoint(GpsPointDto point)
    {
        if (point.Latitude is < -90 or > 90 || point.Longitude is < -180 or > 180)
            throw new HubException("Latitude or longitude is out of range.");

        var timestamp = point.Timestamp.Kind == DateTimeKind.Utc
            ? point.Timestamp
            : point.Timestamp.ToUniversalTime();

        await using var db = await dbFactory.CreateDbContextAsync();

        if (!await db.Sessions.AnyAsync(s => s.Id == point.SessionId))
            throw new HubException($"Session {point.SessionId} does not exist.");

        db.Points.Add(new GpsPoint
        {
            TrackingSessionId = point.SessionId,
            Latitude = point.Latitude,
            Longitude = point.Longitude,
            SpeedKmh = point.SpeedKmh,
            Heading = point.Heading,
            Timestamp = timestamp
        });

        await db.SaveChangesAsync();

        await Clients.All.SendAsync("ReceivePoint", point with { Timestamp = timestamp });
    }

    public async Task EndSession(int sessionId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var session = await db.Sessions.FindAsync(sessionId);
        if (session is null || session.EndedAt is not null) return;

        session.EndedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        logger.LogInformation("Session {Id} ended", sessionId);

        await Clients.All.SendAsync("SessionEnded", sessionId);
    }
}
