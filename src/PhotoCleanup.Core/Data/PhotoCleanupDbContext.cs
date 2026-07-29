using Microsoft.EntityFrameworkCore;

namespace PhotoCleanup.Core.Data;

public class PhotoCleanupDbContext(DbContextOptions<PhotoCleanupDbContext> options) : DbContext(options)
{
    public DbSet<Root> Roots => Set<Root>();
    public DbSet<FileRecord> Files => Set<FileRecord>();
    public DbSet<ImageMeta> ImageMeta => Set<ImageMeta>();
    public DbSet<VideoMeta> VideoMeta => Set<VideoMeta>();
    public DbSet<DupGroup> DupGroups => Set<DupGroup>();
    public DbSet<DupMember> DupMembers => Set<DupMember>();
    public DbSet<ActionRecord> Actions => Set<ActionRecord>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Root>(e =>
        {
            e.HasKey(x => x.RootId);
            e.HasIndex(x => x.Path).IsUnique();
        });

        b.Entity<FileRecord>(e =>
        {
            e.HasKey(x => x.FileId);
            e.HasOne(x => x.Root).WithMany(r => r.Files)
             .HasForeignKey(x => x.RootId).OnDelete(DeleteBehavior.Cascade);

            // Idempotent rescans: one row per physical path per root.
            e.HasIndex(x => new { x.RootId, x.PathHash }).IsUnique();

            // The single most important index: drives the size prefilter.
            e.HasIndex(x => x.SizeBytes).IncludeProperties(x => new { x.FileId, x.RootId, x.ScanState });

            // Exact grouping.
            e.HasIndex(x => x.Sha256).HasFilter("[Sha256] IS NOT NULL");
            e.HasIndex(x => x.QuickHash).HasFilter("[QuickHash] IS NOT NULL");

            // Name-similarity queue.
            e.HasIndex(x => x.NameKey);

            // Worklist scans.
            e.HasIndex(x => new { x.ScanState, x.IsQuarantined });
            e.HasIndex(x => new { x.IsImage, x.IsQuarantined }).HasFilter("[PHash] IS NULL");
            e.HasIndex(x => new { x.IsVideo, x.IsQuarantined }).HasFilter("[VideoFingerprint] IS NULL");
        });

        b.Entity<ImageMeta>(e =>
        {
            e.HasKey(x => x.FileId);
            e.HasOne(x => x.File).WithOne(f => f.ImageMeta)
             .HasForeignKey<ImageMeta>(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<VideoMeta>(e =>
        {
            e.HasKey(x => x.FileId);
            e.HasOne(x => x.File).WithOne(f => f.VideoMeta)
             .HasForeignKey<VideoMeta>(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<DupGroup>(e =>
        {
            e.HasKey(x => x.GroupId);
            e.HasIndex(x => new { x.GroupType, x.ResolvedUtc });
            e.HasIndex(x => x.WastedBytes);
        });

        b.Entity<DupMember>(e =>
        {
            e.HasKey(x => new { x.GroupId, x.FileId });
            e.HasOne(x => x.Group).WithMany(g => g.Members)
             .HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
            // NoAction: deleting a file row must not silently dissolve group history.
            e.HasOne(x => x.File).WithMany()
             .HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.NoAction);
            e.HasIndex(x => x.FileId);
        });

        b.Entity<ActionRecord>(e =>
        {
            e.HasKey(x => x.ActionId);
            e.HasOne(x => x.File).WithMany()
             .HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.NoAction);
            e.HasIndex(x => x.PerformedUtc);
            e.HasIndex(x => new { x.FileId, x.ActionType });
        });
    }
}
