using GpsTracking.Components;
using GpsTracking.Data;
using GpsTracking.Hubs;
using GpsTracking.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Blazor (Interactive Server) + SignalR
// ---------------------------------------------------------------------------
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
});

// ---------------------------------------------------------------------------
// SQLite via EF Core. A DbContext *factory* is used because both the SignalR
// hub (transient) and the Blazor components (long-lived circuits) need short
// lived contexts instead of one shared scoped instance.
// ---------------------------------------------------------------------------
var dbPath = Path.Combine(builder.Environment.ContentRootPath, "tracking.db");
builder.Services.AddDbContextFactory<TrackingDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

// ---------------------------------------------------------------------------
// OSRM demo server (routing + map matching). Note: the API lives on
// router.project-osrm.org; project-osrm.org itself is just the website.
// ---------------------------------------------------------------------------
builder.Services.AddHttpClient<OsrmService>(client =>
{
    client.BaseAddress = new Uri("https://router.project-osrm.org/");
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("GpsTrackingDemo/1.0");
});

builder.Services.AddSingleton<TelemetryCalculator>();

var app = builder.Build();

// ---------------------------------------------------------------------------
// Create tracking.db and its tables on first run - no migrations required.
// ---------------------------------------------------------------------------
using (var scope = app.Services.CreateScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<TrackingDbContext>>();
    using var dbContext = factory.CreateDbContext();
    dbContext.Database.EnsureCreated();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

// HTTPS redirection is intentionally not enabled: the Blazor pages connect to
// the hub on their own server URL, and plain http://localhost avoids any
// dev-certificate trust problems for that server-to-server SignalR connection.
app.UseStaticFiles();
app.UseAntiforgery();

app.MapHub<TrackingHub>("/hubs/tracking");
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
