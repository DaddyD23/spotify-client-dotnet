using Microsoft.EntityFrameworkCore;

namespace SpotifyClient.Web.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<PlayEvent> PlayEvents => Set<PlayEvent>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<AppUser>(e =>
        {
            e.Property(x => x.SpotifyUserId).HasMaxLength(64);
            e.HasIndex(x => x.SpotifyUserId).IsUnique();
            e.Property(x => x.DisplayName).HasMaxLength(200);
        });

        model.Entity<UserSession>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.TokenHash).HasMaxLength(32).IsFixedLength();
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.Property(x => x.GrantedScopes).HasMaxLength(1000);
            e.Property(x => x.RevokedReason).HasMaxLength(100);
            e.Property(x => x.IpAddress).HasMaxLength(45);
            e.Property(x => x.UserAgent).HasMaxLength(512);
            e.HasIndex(x => new { x.UserId, x.RevokedAt });
            e.HasOne(x => x.User)
                .WithMany(u => u.Sessions)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<AuditEvent>(e =>
        {
            e.Property(x => x.Type).HasMaxLength(40);
            e.Property(x => x.Severity).HasMaxLength(10);
            e.Property(x => x.Detail).HasMaxLength(400);
            e.Property(x => x.IpAddress).HasMaxLength(45);
            e.Property(x => x.UserAgent).HasMaxLength(512);
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            // "Delete my data" removes the user's log entries too.
            e.HasOne<AppUser>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<PlayEvent>(e =>
        {
            e.Property(x => x.TrackId).HasMaxLength(22).IsUnicode(false);
            e.Property(x => x.ArtistId).HasMaxLength(22).IsUnicode(false);
            // The Stats page filters by user and date range, then groups by
            // track, artist, hour and day; these indexes cover those queries.
            e.HasIndex(x => new { x.UserId, x.StartedAt });
            e.HasIndex(x => new { x.UserId, x.TrackId });
            e.HasOne<AppUser>()
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
