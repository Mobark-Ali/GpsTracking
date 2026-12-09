# Trackline - real-time GPS tracking and telemetry

ASP.NET Core Blazor Web App (Interactive Server) + SignalR + EF Core SQLite + MapLibre GL JS + the public OSRM demo server.
No API keys.

## Run it

```bash
cd GpsTracking
dotnet run
```

Open two tabs:

- http://localhost:5080/tracker - pick a start and destination on the map, then **Start Simulated Trip**
- http://localhost:5080/monitor (also `/`) - live map, telemetry, Snap to Road, saved sessions and DVR playback

`tracking.db` is created next to the project on first run (`EnsureCreated`, no migrations).

## .NET version

The project targets `net10.0`. On .NET 8 or 9, change `TargetFramework` and the two package versions
in `GpsTracking.csproj` (`8.0.*` or `9.0.*`). Nothing else needs to change.

## Equivalent CLI setup

If you prefer to start from a blank template and copy the files in:

```bash
dotnet new blazor -n GpsTracking --interactivity Server --all-interactive false
cd GpsTracking
dotnet add package Microsoft.EntityFrameworkCore.Sqlite
dotnet add package Microsoft.AspNetCore.SignalR.Client
```

## Layout

| File | Purpose |
|---|---|
| `Models/TrackingEntities.cs` | `TrackingSession`, `GpsPoint` and the DTO records |
| `Data/TrackingDbContext.cs` | EF Core context for SQLite (UTC date handling) |
| `Services/TelemetryCalculator.cs` | Haversine distance, speeds, duration, idle time |
| `Services/OsrmService.cs` | Typed HttpClient: `/route/v1/driving/` and `/match/v1/driving/` |
| `Services/TripSimulator.cs` | Drives a virtual car along a route with drift, speed changes and stops |
| `Hubs/TrackingHub.cs` | Persists points through `IDbContextFactory` and broadcasts them |
| `wwwroot/js/trackingMap.js` | MapLibre interop module |
| `Components/Pages/Tracker.razor` | Simulator / device GPS source |
| `Components/Pages/Monitor.razor` | Live map, telemetry, snap-to-road, DVR |
|---|---|

## Notes

- The OSRM API host is `router.project-osrm.org`. `project-osrm.org` is only the project website.
- The OSRM demo server is for light use. Snap to Road sends at most 100 sampled points.
- Device GPS needs a secure context: `http://localhost` qualifies, a plain `http://` LAN address does not.
- Average speed is total distance divided by total elapsed time, so stops lower it.
