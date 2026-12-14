using Microsoft.EntityFrameworkCore;
using OneArr.Domain;

namespace OneArr.Infrastructure.Persistence;

public class OneArrDbContext : DbContext
{
    public OneArrDbContext(DbContextOptions<OneArrDbContext> options) : base(options) { }

    public DbSet<MediaItem> MediaItems => Set<MediaItem>();
    public DbSet<Season> Seasons => Set<Season>();
    public DbSet<Episode> Episodes => Set<Episode>();
    public DbSet<QualityProfile> QualityProfiles => Set<QualityProfile>();
    public DbSet<IndexerConfig> Indexers => Set<IndexerConfig>();
    public DbSet<IndexerHealth> IndexerHealth => Set<IndexerHealth>();
    public DbSet<DownloadClientConfig> DownloadClients => Set<DownloadClientConfig>();
    public DbSet<DownloadJob> DownloadJobs => Set<DownloadJob>();
    public DbSet<DownloadClientHealth> DownloadClientHealth => Set<DownloadClientHealth>();
    public DbSet<ImportPreview> ImportPreviews => Set<ImportPreview>();
    public DbSet<ImportRecord> ImportRecords => Set<ImportRecord>();
    public DbSet<FileRecord> FileRecords => Set<FileRecord>();
    public DbSet<JobHistory> JobHistories => Set<JobHistory>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<SearchAttempt> SearchAttempts => Set<SearchAttempt>();
    public DbSet<LibraryRoot> LibraryRoots => Set<LibraryRoot>();
    public DbSet<PathMapping> PathMappings => Set<PathMapping>();
    public DbSet<MediaFile> MediaFiles => Set<MediaFile>();
    public DbSet<MediaFileEpisode> MediaFileEpisodes => Set<MediaFileEpisode>();
    public DbSet<LibraryScanPlan> LibraryScanPlans => Set<LibraryScanPlan>();
    public DbSet<ProblemDismissal> ProblemDismissals => Set<ProblemDismissal>();
    public DbSet<BlocklistEntry> Blocklist => Set<BlocklistEntry>();
    public DbSet<LibraryIgnore> LibraryIgnores => Set<LibraryIgnore>();
    public DbSet<QuarantinedFile> QuarantinedFiles => Set<QuarantinedFile>();
    public DbSet<ReencodeJob> ReencodeJobs => Set<ReencodeJob>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<MediaItem>(e =>
        {
            e.HasIndex(x => new { x.MediaType, x.Provider, x.ProviderId }).IsUnique();
            e.Property(x => x.MediaType).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Provider).HasMaxLength(32);
            e.Property(x => x.ProviderId).HasMaxLength(64);
            e.HasOne(x => x.QualityProfile).WithMany().HasForeignKey(x => x.QualityProfileId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Season>(e =>
        {
            e.HasIndex(x => new { x.MediaItemId, x.SeasonNumber }).IsUnique();
            e.HasOne<MediaItem>().WithMany(m => m.Seasons).HasForeignKey(x => x.MediaItemId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Episode>(e =>
        {
            e.HasIndex(x => new { x.MediaItemId, x.SeasonNumber, x.EpisodeNumber }).IsUnique();
            e.HasIndex(x => new { x.Provider, x.ProviderId });
            e.HasOne<MediaItem>().WithMany(m => m.Episodes).HasForeignKey(x => x.MediaItemId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<DownloadJob>(e =>
        {
            e.HasIndex(x => x.Hash);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => new { x.MediaItemId, x.EpisodeId, x.Status });
            e.HasIndex(x => x.DownloadClientId);
            e.Property(x => x.MediaType).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            // Stored like Status, so the two can be compared in SQL.
            e.Property(x => x.NotifiedStatus).HasConversion<string>().HasMaxLength(16);
        });

        b.Entity<DownloadClientHealth>(e =>
        {
            e.HasKey(x => x.DownloadClientId);
        });

        b.Entity<IndexerHealth>(e =>
        {
            e.HasKey(x => x.IndexerId);
        });

        b.Entity<ImportPreview>(e =>
        {
            e.HasIndex(x => x.DownloadJobId);
        });

        b.Entity<ImportRecord>(e =>
        {
            e.Property(x => x.Action).HasConversion<string>().HasMaxLength(16);
        });

        b.Entity<SearchAttempt>(e =>
        {
            e.HasIndex(x => x.ItemKey).IsUnique();
            e.HasIndex(x => x.NextAttemptAt);
            e.Property(x => x.LastOutcome).HasConversion<string>().HasMaxLength(32);
        });

        b.Entity<LibraryRoot>(e =>
        {
            e.HasIndex(x => new { x.MediaType, x.PathKey }).IsUnique();
            e.Property(x => x.MediaType).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.LastState).HasConversion<string>().HasMaxLength(16);
        });

        b.Entity<PathMapping>(e =>
        {
            e.HasIndex(x => new { x.MediaType, x.SourcePrefix }).IsUnique();
            e.Property(x => x.MediaType).HasConversion<string>().HasMaxLength(16);
        });

        b.Entity<MediaFile>(e =>
        {
            e.HasIndex(x => x.PathKey).IsUnique();
            e.HasIndex(x => x.MediaItemId);
            e.HasIndex(x => x.LibraryRootId);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.HasOne<MediaItem>().WithMany().HasForeignKey(x => x.MediaItemId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<LibraryRoot>().WithMany().HasForeignKey(x => x.LibraryRootId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<MediaFileEpisode>(e =>
        {
            e.HasKey(x => new { x.MediaFileId, x.EpisodeId });
            e.HasIndex(x => x.EpisodeId);
            e.HasOne(x => x.MediaFile).WithMany(f => f.EpisodeLinks).HasForeignKey(x => x.MediaFileId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Episode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<QuarantinedFile>(e =>
        {
            e.HasIndex(x => x.MediaFileId);
            e.HasIndex(x => new { x.State, x.QuarantinedAtUtc });
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(16);
            // No FK to MediaFile on purpose: the quarantine record must survive anything that
            // happens to the library row, because it is the only map back to the held bytes.
        });

        b.Entity<ReencodeJob>(e =>
        {
            e.HasIndex(x => x.MediaFileId);
            e.HasIndex(x => new { x.Status, x.CreatedUtc });
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.TargetCodec).HasMaxLength(16);
            e.Property(x => x.Encoder).HasMaxLength(32);
            // No FK to MediaFile on purpose, like QuarantinedFile: the job record (and its
            // quarantine path) must survive anything that happens to the library row.
        });

        b.Entity<ProblemDismissal>(e => e.HasIndex(x => x.Key).IsUnique());
        b.Entity<BlocklistEntry>(e => e.HasIndex(x => x.InfoHash));
        b.Entity<LibraryIgnore>(e => e.HasIndex(x => x.PathKey).IsUnique());
        // Existing files are original releases (revision 1), not "revision 0", or every release would look like a proper of them.
        b.Entity<MediaFile>().Property(x => x.Revision).HasDefaultValue(1);

        b.Entity<FileRecord>(e => e.HasIndex(x => x.Path).IsUnique());
        b.Entity<AppSetting>(e => e.HasKey(x => x.Key));
    }
}
