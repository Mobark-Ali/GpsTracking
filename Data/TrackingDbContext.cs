using GpsTracking.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace GpsTracking.Data;

public class TrackingDbContext(DbContextOptions<TrackingDbContext> options) : DbContext(options)
{
    public DbSet<TrackingSession> Sessions => Set<TrackingSession>();
    public DbSet<GpsPoint> Points => Set<GpsPoint>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // SQLite has no real date type, so EF reads DateTimes back with Kind = Unspecified.
        // Everything we store is UTC, so mark it as UTC on the way out. That way JSON
        // serialisation emits a trailing "Z" and ToLocalTime() works as expected.
        var utc = new ValueConverter<DateTime, DateTime>(
            v => v,
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        var utcNullable = new ValueConverter<DateTime?, DateTime?>(
            v => v,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

        modelBuilder.Entity<TrackingSession>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.StartedAt).HasConversion(utc);
            e.Property(x => x.EndedAt).HasConversion(utcNullable);

            e.HasMany(x => x.Points)
             .WithOne(p => p.TrackingSession)
             .HasForeignKey(p => p.TrackingSessionId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GpsPoint>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Timestamp).HasConversion(utc);
            e.HasIndex(x => new { x.TrackingSessionId, x.Timestamp });
        });
    }
}
