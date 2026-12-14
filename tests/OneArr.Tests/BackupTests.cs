using System.IO.Compression;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OneArr.Domain;
using OneArr.Infrastructure.Persistence;
using OneArr.Infrastructure.Providers;
using OneArr.Infrastructure.Services;

namespace OneArr.Tests;

/// <summary>
/// Backup/restore: the secrets design (scrubbed by default, passphrase-encrypted in full),
/// restore validation that changes nothing on a bad archive, retention, scheduling, and
/// round-trips through the staged startup swap. Each test uses a throwaway config folder
/// with a real migrated database file, like production.
/// </summary>
public class BackupTests
{
    private const string TmdbSecret = "tmdb-SECRET-0123456789";
    private const string WebhookSecret = "https://discord.example/api/webhooks/123/WEBHOOK-SECRET-token";
    private const string AdminHash = "pbkdf2-sha256$210000$c2FsdA==$ADMIN-HASH-SECRET";
    private const string IndexerSecret = "indexer-APIKEY-SECRET";
    private const string NativeSecret = "native1:NATIVE-TRACKER-SECRET-BLOB";
    private const string ClientSecret = "client-PASSWORD-SECRET";
    private const string PasskeySecret = "PASSKEY-SECRET-abcdef";
    private const string Passphrase = "correct horse battery staple";

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class World : IDisposable
    {
        public string ConfigDir { get; } = Path.Combine(Path.GetTempPath(), "onearr-backup-" + Guid.NewGuid().ToString("N"));
        public string DbPath => Path.Combine(ConfigDir, "onearr.db");
        public string BackupFolder => Path.Combine(ConfigDir, "backups");
        public FakeTime Time { get; } = new();
        public IDbContextFactory<OneArrDbContext> Factory { get; }
        public BackupService Backups { get; }

        public World()
        {
            Directory.CreateDirectory(ConfigDir);
            File.WriteAllText(Path.Combine(ConfigDir, "secret.key"),
                Convert.ToBase64String(new byte[32]) + "\n");
            var services = new ServiceCollection();
            services.AddDbContextFactory<OneArrDbContext>(o => o.UseSqlite($"Data Source={DbPath}"));
            Factory = services.BuildServiceProvider().GetRequiredService<IDbContextFactory<OneArrDbContext>>();
            using (var db = Factory.CreateDbContext()) db.Database.Migrate();
            Backups = new BackupService(Factory, new SettingsStore(Factory), Time,
                NullLogger<BackupService>.Instance, DbPath, "9.9.9");
        }

        public async Task SeedAsync()
        {
            await using var db = await Factory.CreateDbContextAsync();
            var profile = new QualityProfile { Name = "HD-1080p", MinResolution = 720, CutoffResolution = 1080 };
            db.QualityProfiles.Add(profile);
            await db.SaveChangesAsync();
            db.MediaItems.Add(new MediaItem
            {
                MediaType = MediaType.Movie, ProviderId = "42", Title = "Example Movie", Year = 2026,
                QualityProfileId = profile.Id, RootFolder = "/media/movies",
            });
            db.LibraryRoots.Add(new LibraryRoot { MediaType = MediaType.Movie, Path = "/media/movies", PathKey = "/media/movies" });
            db.Indexers.Add(new IndexerConfig { Name = "Torznab One", BaseUrl = "https://indexer.example/", ApiKey = IndexerSecret });
            db.Indexers.Add(new IndexerConfig { Name = "Native One", BaseUrl = "https://tracker.example/", ApiKey = NativeSecret });
            db.Indexers.Add(new IndexerConfig { Name = "RSS One", BaseUrl = "https://rss.example/", ApiKey = PublicRssClient.ProtocolMarker });
            db.DownloadClients.Add(new DownloadClientConfig
            {
                Name = "qbit", BaseUrl = "http://user:URLPASS-SECRET@localhost:8080/",
                Username = "admin", Password = ClientSecret,
            });
            db.DownloadJobs.Add(new DownloadJob
            {
                MediaType = MediaType.Movie, ReleaseTitle = "Example.Movie.2026.1080p",
                Link = $"https://tracker.example/download/1.torrent?passkey={PasskeySecret}",
            });
            db.DownloadJobs.Add(new DownloadJob
            {
                MediaType = MediaType.Movie, ReleaseTitle = "Example.Movie.2026.720p",
                Link = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567",
            });
            db.Settings.AddRange(
                new AppSetting { Key = SettingKeys.AdminPasswordHash, Value = AdminHash },
                new AppSetting { Key = SettingKeys.TmdbApiKey, Value = TmdbSecret },
                new AppSetting { Key = SettingKeys.NotifyWebhook, Value = WebhookSecret },
                new AppSetting { Key = SettingKeys.AutomaticGrab, Value = "True" },
                new AppSetting { Key = "future.someApiToken", Value = "FUTURE-TOKEN-SECRET" },
                new AppSetting { Key = SettingKeys.MediaRoot, Value = "/media" });
            await db.SaveChangesAsync();
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(ConfigDir, recursive: true); } catch { /* temp cleanup */ }
        }
    }

    private static async Task<byte[]> DecompressedArchiveBytesAsync(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        using var all = new MemoryStream();
        foreach (var entry in zip.Entries)
        {
            await using var stream = entry.Open();
            await stream.CopyToAsync(all);
        }
        return all.ToArray();
    }

    private static void AssertAbsent(byte[] haystack, params string[] needles)
    {
        var text = Encoding.Latin1.GetString(haystack);
        foreach (var needle in needles)
            Assert.DoesNotContain(needle, text);
    }

    [Fact]
    public async Task DefaultBackupExcludesEverySecretFromTheArchiveBytes()
    {
        using var world = new World();
        await world.SeedAsync();
        var info = await world.Backups.CreateBackupAsync(null, "manual");
        Assert.Equal(BackupService.SecretsExcluded, info.SecretsMode);
        Assert.EndsWith(".zip", info.Name);

        // Search the decompressed entries: zip compression alone would hide plaintext.
        var bytes = await DecompressedArchiveBytesAsync(Path.Combine(world.BackupFolder, info.Name));
        AssertAbsent(bytes, TmdbSecret, WebhookSecret, "WEBHOOK-SECRET", AdminHash, "ADMIN-HASH-SECRET",
            IndexerSecret, NativeSecret, "NATIVE-TRACKER-SECRET", ClientSecret, PasskeySecret,
            "URLPASS-SECRET", "FUTURE-TOKEN-SECRET");
        // Non-secret data survives: catalog, the RSS protocol marker, magnet links, plain settings.
        var text = Encoding.Latin1.GetString(bytes);
        Assert.Contains("Example Movie", text);
        Assert.Contains(PublicRssClient.ProtocolMarker, text);
        Assert.Contains("magnet:?xt=urn:btih:", text);
        Assert.Contains("/media", text);
        // The live database is untouched by scrubbing the copy.
        await using var db = await world.Factory.CreateDbContextAsync();
        Assert.Equal(TmdbSecret, (await db.Settings.FindAsync(SettingKeys.TmdbApiKey))!.Value);
        Assert.Equal(IndexerSecret, (await db.Indexers.FirstAsync(i => i.Name == "Torznab One")).ApiKey);
    }

    [Fact]
    public async Task EncryptedBackupHidesSecretsAndRestoresThemInFull()
    {
        using var world = new World();
        await world.SeedAsync();
        var info = await world.Backups.CreateBackupAsync(Passphrase, "manual");
        Assert.Equal(BackupService.SecretsEncrypted, info.SecretsMode);
        var path = Path.Combine(world.BackupFolder, info.Name);
        AssertAbsent(await File.ReadAllBytesAsync(path), TmdbSecret, ClientSecret, "Example Movie");

        // Wrong passphrase: rejected, nothing staged, live data unchanged.
        await Assert.ThrowsAsync<ArgumentException>(
            () => world.Backups.PreviewRestoreFromFolderAsync(info.Name, "wrong passphrase here"));
        Assert.False(world.Backups.HasPendingRestore);

        // Change live state, then restore the encrypted backup over it.
        await using (var db = await world.Factory.CreateDbContextAsync())
        {
            db.MediaItems.RemoveRange(db.MediaItems);
            (await db.Settings.FindAsync(SettingKeys.TmdbApiKey))!.Value = "changed-key";
            await db.SaveChangesAsync();
        }
        var preview = await world.Backups.PreviewRestoreFromFolderAsync(info.Name, Passphrase);
        Assert.Equal(BackupService.SecretsEncrypted, preview.SecretsMode);
        Assert.Equal(1, preview.Archive.MediaItems);
        Assert.Equal(0, preview.Current.MediaItems);
        var message = await world.Backups.ApplyRestoreAsync(preview.StagingId);
        Assert.Contains("Restart", message);
        Assert.True(world.Backups.HasPendingRestore);
        // A pre-restore safety backup exists, and the live DB still has the changed state.
        Assert.Contains(await world.Backups.ListBackupsAsync(), b => b.Name.Contains("-pre-restore"));
        await using (var db = await world.Factory.CreateDbContextAsync())
            Assert.Equal("changed-key", (await db.Settings.FindAsync(SettingKeys.TmdbApiKey))!.Value);

        // Startup swap, then the catalog and secrets are back; automation was forced off.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var note = BackupService.ApplyPendingRestore(world.ConfigDir, world.DbPath);
        Assert.NotNull(note);
        Assert.False(world.Backups.HasPendingRestore);
        Assert.True(Directory.EnumerateFiles(world.ConfigDir, "onearr.db.pre-restore-*").Any());
        await using var restored = await world.Factory.CreateDbContextAsync();
        Assert.Equal("Example Movie", (await restored.MediaItems.SingleAsync()).Title);
        Assert.Equal(TmdbSecret, (await restored.Settings.FindAsync(SettingKeys.TmdbApiKey))!.Value);
        Assert.Equal(ClientSecret, (await restored.DownloadClients.SingleAsync()).Password);
        Assert.Equal("False", (await restored.Settings.FindAsync(SettingKeys.AutomaticGrab))!.Value);
        Assert.Equal("True", (await restored.Settings.FindAsync(SettingKeys.DryRunImport))!.Value);
    }

    [Fact]
    public async Task ScrubbedRestorePreservesCatalogAndCarriesOverMatchingCurrentSecrets()
    {
        using var world = new World();
        await world.SeedAsync();
        var info = await world.Backups.CreateBackupAsync(null, "manual");

        // After the backup: rotate the TMDb key, lose the catalog entry.
        await using (var db = await world.Factory.CreateDbContextAsync())
        {
            db.MediaItems.RemoveRange(db.MediaItems);
            (await db.Settings.FindAsync(SettingKeys.TmdbApiKey))!.Value = "rotated-key";
            await db.SaveChangesAsync();
        }
        var preview = await world.Backups.PreviewRestoreFromFolderAsync(info.Name, null);
        Assert.Equal(1, preview.Archive.MediaItems);
        Assert.Contains(preview.Warnings, w => w.Contains("Secrets are not in this backup"));
        await world.Backups.ApplyRestoreAsync(preview.StagingId);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        BackupService.ApplyPendingRestore(world.ConfigDir, world.DbPath);

        await using var restored = await world.Factory.CreateDbContextAsync();
        Assert.Equal("Example Movie", (await restored.MediaItems.SingleAsync()).Title);
        // Current secrets carried over where they match; the rotated key wins over the backup era.
        Assert.Equal("rotated-key", (await restored.Settings.FindAsync(SettingKeys.TmdbApiKey))!.Value);
        Assert.Equal(AdminHash, (await restored.Settings.FindAsync(SettingKeys.AdminPasswordHash))!.Value);
        Assert.Equal(IndexerSecret, (await restored.Indexers.FirstAsync(i => i.Name == "Torznab One")).ApiKey);
        Assert.Equal(ClientSecret, (await restored.DownloadClients.SingleAsync()).Password);
        Assert.Equal("False", (await restored.Settings.FindAsync(SettingKeys.AutomaticGrab))!.Value);
    }

    [Fact]
    public async Task CorruptOrForeignArchivesAreRejectedAndChangeNothing()
    {
        using var world = new World();
        await world.SeedAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => world.Backups.PreviewRestoreAsync(
            new MemoryStream(Encoding.UTF8.GetBytes("not a zip at all")), null));

        // A zip with the right entry names but a garbage database.
        var garbage = new MemoryStream();
        using (var zip = new ZipArchive(garbage, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
                await w.WriteAsync("{\"formatVersion\":1,\"appVersion\":\"9.9.9\",\"createdUtc\":\"2026-12-13T12:00:00Z\"," +
                    "\"schemaMigration\":\"x\",\"secretsMode\":\"excluded\",\"includesSecretKey\":false," +
                    "\"counts\":{\"mediaItems\":0,\"qualityProfiles\":0,\"libraryRoots\":0,\"settingsKeys\":0,\"indexers\":0,\"downloadClients\":0}}");
            await using var dbEntry = zip.CreateEntry("onearr.db").Open();
            await dbEntry.WriteAsync(Encoding.UTF8.GetBytes("SQLite format 3\0garbagegarbage"));
        }
        garbage.Position = 0;
        await Assert.ThrowsAsync<ArgumentException>(() => world.Backups.PreviewRestoreAsync(garbage, null));

        // A real backup whose schema claims a migration from the future.
        var info = await world.Backups.CreateBackupAsync(null, "manual");
        var futurePath = Path.Combine(world.ConfigDir, "future.zip");
        await RewriteArchiveDbAsync(Path.Combine(world.BackupFolder, info.Name), futurePath, async dbPath =>
        {
            var services = new ServiceCollection();
            services.AddDbContextFactory<OneArrDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"));
            var factory = services.BuildServiceProvider().GetRequiredService<IDbContextFactory<OneArrDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ('29990101000000_FromTheFuture', '10.0.0')");
        });
        await using (var stream = File.OpenRead(futurePath))
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => world.Backups.PreviewRestoreAsync(stream, null));
            Assert.Contains("newer version", ex.Message);
        }

        Assert.False(world.Backups.HasPendingRestore);
        await using var live = await world.Factory.CreateDbContextAsync();
        Assert.Equal(1, await live.MediaItems.CountAsync());
        Assert.Equal(TmdbSecret, (await live.Settings.FindAsync(SettingKeys.TmdbApiKey))!.Value);
    }

    private static async Task RewriteArchiveDbAsync(string sourceZip, string destZip, Func<string, Task> mutateDb)
    {
        var tempDb = Path.Combine(Path.GetTempPath(), "onearr-rewrite-" + Guid.NewGuid().ToString("N") + ".db");
        byte[] manifest;
        using (var zip = ZipFile.OpenRead(sourceZip))
        {
            await using (var entry = zip.GetEntry("onearr.db")!.Open())
            await using (var file = File.Create(tempDb))
                await entry.CopyToAsync(file);
            using var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open());
            manifest = Encoding.UTF8.GetBytes(await reader.ReadToEndAsync());
        }
        await mutateDb(tempDb);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using (var zip = new ZipArchive(File.Create(destZip), ZipArchiveMode.Create))
        {
            await using (var entry = zip.CreateEntry("manifest.json").Open())
                await entry.WriteAsync(manifest);
            await using var dbEntry = zip.CreateEntry("onearr.db").Open();
            await using var file = File.OpenRead(tempDb);
            await file.CopyToAsync(dbEntry);
        }
        File.Delete(tempDb);
    }

    [Fact]
    public async Task RetentionPrunesOldestRegularBackupsOnly()
    {
        using var world = new World();
        await world.SeedAsync();
        await world.Backups.SetScheduleAsync(true, 24, 3, null);
        Directory.CreateDirectory(world.BackupFolder);
        var unrelated = Path.Combine(world.BackupFolder, "keep-me.txt");
        await File.WriteAllTextAsync(unrelated, "not a backup");
        var safety = Path.Combine(world.BackupFolder, "onearr-backup-20200101-000000-pre-restore.zip");
        await File.WriteAllTextAsync(safety, "safety");

        for (var i = 0; i < 5; i++)
        {
            world.Time.Now = world.Time.Now.AddHours(1);
            await world.Backups.CreateBackupAsync(null, "manual");
        }
        var listed = await world.Backups.ListBackupsAsync();
        Assert.Equal(3, listed.Count(b => !b.Name.Contains("-pre-restore")));
        Assert.Contains(listed, b => b.Name.Contains("-pre-restore"));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(safety));
    }

    [Fact]
    public async Task ScheduledBackupRunsWhenDueAndRecordsSuccess()
    {
        using var world = new World();
        await world.SeedAsync();
        await world.Backups.SetScheduleAsync(true, 24, 7, null);
        // First check only stamps the baseline; nothing is written unasked.
        Assert.False(await world.Backups.IsScheduledDueAsync());
        Assert.Empty(await world.Backups.ListBackupsAsync());

        world.Time.Now = world.Time.Now.AddHours(25);
        Assert.True(await world.Backups.IsScheduledDueAsync());
        var message = await world.Backups.RunScheduledAsync();
        Assert.Contains("secrets excluded", message);
        Assert.Single(await world.Backups.ListBackupsAsync());
        var schedule = await world.Backups.GetScheduleAsync();
        Assert.NotNull(schedule.LastSuccessUtc);
        Assert.Null(schedule.LastError);
        Assert.False(await world.Backups.IsScheduledDueAsync());

        await world.Backups.SetScheduleAsync(false, 24, 7, null);
        world.Time.Now = world.Time.Now.AddDays(7);
        Assert.False(await world.Backups.IsScheduledDueAsync());
    }

    [Fact]
    public async Task ShortPassphraseAndBadScheduleValuesAreRejected()
    {
        using var world = new World();
        await world.SeedAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => world.Backups.CreateBackupAsync("short", "manual"));
        await Assert.ThrowsAsync<ArgumentException>(() => world.Backups.SetScheduleAsync(true, 0, 7, null));
        await Assert.ThrowsAsync<ArgumentException>(() => world.Backups.SetScheduleAsync(true, 24, 0, null));
        await Assert.ThrowsAsync<ArgumentException>(() => world.Backups.SetScheduleAsync(true, 24, 7, "relative/path"));
        Assert.Empty(await world.Backups.ListBackupsAsync());
    }
}
