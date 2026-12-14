using System.Data.Common;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OneArr.Domain;
using OneArr.Infrastructure.Persistence;
using OneArr.Infrastructure.Providers;
using OneArr.Infrastructure.Security;

namespace OneArr.Infrastructure.Services;

/// <summary>
/// Backup and restore of OneArr's own database and settings. Media files are never touched.
///
/// Secrets design (the crux): the database itself holds secrets — the admin password hash,
/// the TMDb API key and notification webhook in Settings, indexer API keys (or the encrypted
/// native-tracker credential blob) in Indexers, download-client passwords in DownloadClients,
/// and private-tracker passkeys inside http download links in DownloadJobs. A raw database
/// copy in a zip would leak all of them, so there are exactly two archive modes:
///
/// 1. Default, "excluded": a consistent snapshot (VACUUM INTO, never a live file copy) is
///    scrubbed — secret settings deleted (known keys plus any key that looks secret-bearing),
///    indexer keys and client passwords blanked, non-magnet download links blanked, URL
///    userinfo stripped, diagnostic history dropped — then VACUUMed so the scrubbed values
///    do not survive in free pages. config/secret.key is never included. The zip is safe to
///    store or share. On restore, secrets already present on this install are carried over
///    where the indexer/client/settings key still matches; the rest must be re-entered.
/// 2. Passphrase, "encrypted": the unscrubbed snapshot plus secret.key (so native tracker
///    credentials and sessions survive) inside a zip that is encrypted whole with
///    PBKDF2-HMAC-SHA256 + AES-256-GCM (see BackupArchiveCrypto). The passphrase is never
///    stored, which is also why scheduled backups are always mode 1.
///
/// Restore is preview -> explicit confirm -> apply. Apply revalidates the staged archive,
/// takes a safety backup of the current state, and stages the restored database beside the
/// live one; the swap happens at next startup (ApplyPendingRestore, under the instance lock,
/// before migrations run) because replacing a SQLite file under a running process with pooled
/// connections and a background scheduler is how databases get corrupted. The replaced
/// database and secret.key are renamed aside, never deleted. A bad archive changes nothing.
/// Restoring also forces automatic grabbing/importing off and dry-run import on: restored
/// paths and clients may be stale, so automation is re-enabled deliberately, not by accident.
/// </summary>
public sealed class BackupService
{
    public const string SecretsExcluded = "excluded";
    public const string SecretsEncrypted = "encrypted";
    private const int FormatVersion = 1;
    private const long MaxArchiveBytes = 1024L * 1024 * 1024;
    private const long MaxDatabaseBytes = 2L * 1024 * 1024 * 1024;
    private const string FilePrefix = "onearr-backup-";

    // Settings rows that must never leave the machine in a plain archive: the known secret
    // keys, plus any future key whose name looks secret-bearing (fail closed on new keys).
    private const string SecretSettingPredicate =
        "(Key IN ('auth.passwordHash', 'tmdb.apiKey', 'notify.webhook')" +
        " OR lower(Key) LIKE '%password%' OR lower(Key) LIKE '%secret%' OR lower(Key) LIKE '%token%'" +
        " OR lower(Key) LIKE '%apikey%' OR lower(Key) LIKE '%api_key%' OR lower(Key) LIKE '%webhook%'" +
        " OR lower(Key) LIKE '%credential%')";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly IDbContextFactory<OneArrDbContext> _db;
    private readonly SettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<BackupService> _log;
    private readonly string _databasePath;
    private readonly string _configDir;
    private readonly string _appVersion;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public BackupService(IDbContextFactory<OneArrDbContext> db, SettingsStore settings, TimeProvider time,
        ILogger<BackupService> log, string databasePath, string appVersion)
    {
        _db = db;
        _settings = settings;
        _time = time;
        _log = log;
        _databasePath = Path.GetFullPath(databasePath);
        _configDir = Path.GetDirectoryName(_databasePath)!;
        _appVersion = appVersion;
    }

    public sealed record BackupCounts(int MediaItems, int QualityProfiles, int LibraryRoots,
        int SettingsKeys, int Indexers, int DownloadClients);

    public sealed record BackupManifest(int FormatVersion, string AppVersion, DateTimeOffset CreatedUtc,
        string SchemaMigration, string SecretsMode, bool IncludesSecretKey, BackupCounts Counts);

    public sealed record BackupInfo(string Name, long SizeBytes, DateTimeOffset CreatedUtc, string SecretsMode,
        string? AppVersion, string? SchemaMigration);

    public sealed record BackupSchedule(bool Enabled, int IntervalHours, int Retention, string Folder,
        DateTimeOffset? LastSuccessUtc, string? LastError, DateTimeOffset? NextDueUtc);

    public sealed record RestorePreview(string StagingId, string SecretsMode, string AppVersion,
        DateTimeOffset CreatedUtc, string SchemaMigration, BackupCounts Archive, BackupCounts Current,
        IReadOnlyList<string> Warnings);

    private string DefaultFolder => Path.Combine(_configDir, "backups");
    private string StagingDir => Path.Combine(_configDir, "restore-staging");
    private string PendingMarkerPath => Path.Combine(_configDir, "restore-pending.json");
    private string PendingDbPath => Path.Combine(_configDir, "restore-pending.db");
    private string PendingSecretKeyPath => Path.Combine(_configDir, "restore-pending.secretkey");
    private string SecretKeyPath => Path.Combine(_configDir, "secret.key");

    public bool HasPendingRestore => File.Exists(PendingMarkerPath);

    // ------------------------------------------------------------------ schedule

    public async Task<BackupSchedule> GetScheduleAsync(CancellationToken ct = default)
    {
        var enabled = await _settings.GetBoolAsync(SettingKeys.BackupEnabled, true, ct);
        var interval = ParseInt(await _settings.GetAsync(SettingKeys.BackupIntervalHours, ct), 24, 1, 24 * 30);
        var retention = ParseInt(await _settings.GetAsync(SettingKeys.BackupRetention, ct), 7, 1, 100);
        var folder = await _settings.GetAsync(SettingKeys.BackupFolder, ct);
        var lastSuccess = DateTimeOffset.TryParse(await _settings.GetAsync(SettingKeys.BackupLastSuccessUtc, ct), out var parsed)
            ? parsed : (DateTimeOffset?)null;
        var lastError = await _settings.GetAsync(SettingKeys.BackupLastError, ct);
        var baseline = DateTimeOffset.TryParse(await _settings.GetAsync(SettingKeys.BackupScheduleBaselineUtc, ct), out var b)
            ? b : (DateTimeOffset?)null;
        var anchor = lastSuccess is { } success && baseline is { } baseAt
            ? (success > baseAt ? success : baseAt)
            : lastSuccess ?? baseline;
        return new BackupSchedule(enabled, interval, retention,
            string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder,
            lastSuccess, lastError,
            enabled ? (anchor?.AddHours(interval) ?? _time.GetUtcNow().AddHours(interval)) : null);
    }

    public async Task<BackupSchedule> SetScheduleAsync(bool enabled, int intervalHours, int retention, string? folder,
        CancellationToken ct = default)
    {
        if (intervalHours is < 1 or > 24 * 30) throw new ArgumentException("Backup interval must be between 1 hour and 30 days");
        if (retention is < 1 or > 100) throw new ArgumentException("Backups to keep must be between 1 and 100");
        string? storedFolder = null;
        if (!string.IsNullOrWhiteSpace(folder))
        {
            if (!Path.IsPathFullyQualified(folder.Trim()))
                throw new ArgumentException("Backup folder must be an absolute path");
            storedFolder = Path.GetFullPath(folder.Trim());
        }
        await _settings.SetManyAsync(new Dictionary<string, string?>
        {
            [SettingKeys.BackupEnabled] = enabled.ToString(),
            [SettingKeys.BackupIntervalHours] = intervalHours.ToString(),
            [SettingKeys.BackupRetention] = retention.ToString(),
            [SettingKeys.BackupFolder] = storedFolder,
        }, ct);
        return await GetScheduleAsync(ct);
    }

    /// <summary>Due when enabled and the interval has passed since the last successful backup.
    /// The first check after install/enabling only stamps the baseline, so a fresh install does
    /// not write a backup unasked minutes after first start; the first scheduled backup lands
    /// one interval later (a manual backup is available immediately).</summary>
    public async Task<bool> IsScheduledDueAsync(CancellationToken ct = default)
    {
        var schedule = await GetScheduleAsync(ct);
        if (!schedule.Enabled) return false;
        if (await _settings.GetAsync(SettingKeys.BackupScheduleBaselineUtc, ct) is null)
        {
            await _settings.SetAsync(SettingKeys.BackupScheduleBaselineUtc, _time.GetUtcNow().ToString("o"), ct);
            if (schedule.LastSuccessUtc is null) return false;
        }
        return schedule.NextDueUtc is { } due && _time.GetUtcNow() >= due;
    }

    /// <summary>Runs one scheduled backup. Failures are recorded for the Settings page and
    /// rethrown so the job history shows them; they never crash the host.</summary>
    public async Task<string> RunScheduledAsync(CancellationToken ct = default)
    {
        try
        {
            var info = await CreateBackupAsync(null, "scheduled", ct);
            return $"Backup {info.Name} written ({info.SizeBytes} bytes, secrets excluded)";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Scheduled backup failed: {Message}", ex.Message);
            try { await _settings.SetAsync(SettingKeys.BackupLastError, ex.Message, CancellationToken.None); }
            catch { /* the job history already records the failure */ }
            throw;
        }
    }

    // ------------------------------------------------------------------ export

    /// <summary>Creates one archive in the backup folder. With a passphrase the archive is a
    /// full encrypted backup including secrets; without one secrets are scrubbed out.
    /// Reason is "manual", "scheduled" or "pre-restore" (the safety backup taken by restore).</summary>
    public async Task<BackupInfo> CreateBackupAsync(string? passphrase, string reason, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return await CreateBackupCoreAsync(passphrase, reason, ct); }
        finally { _gate.Release(); }
    }

    // Caller holds _gate (restore apply takes its safety backup through here).
    private async Task<BackupInfo> CreateBackupCoreAsync(string? passphrase, string reason, CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "onearr-backup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var schedule = await GetScheduleAsync(ct);
            Directory.CreateDirectory(schedule.Folder);
            Directory.CreateDirectory(tempDir);
            var snapshotPath = Path.Combine(tempDir, "onearr.db");
            var knownMigrations = await SnapshotAsync(snapshotPath, ct);
            var encrypted = !string.IsNullOrEmpty(passphrase);
            var includesSecretKey = encrypted && File.Exists(SecretKeyPath);

            await using (var copy = OpenFileDb(snapshotPath, readOnly: false))
            {
                var conn = await OpenConnectionAsync(copy, ct);
                await ExecuteAsync(conn, "PRAGMA secure_delete=ON", ct);
                // Import previews are transient, fingerprinted against the state they were made
                // in; carrying them into a restored database could only confuse an apply.
                if (await TableExistsAsync(conn, "ImportPreviews", ct))
                    await ExecuteAsync(conn, "DELETE FROM ImportPreviews", ct);
                if (!encrypted) await ScrubSecretsAsync(conn, ct);
                await EnsureMigrationHistoryAsync(conn, knownMigrations, ct);
                // Single self-contained file: no -wal sidecar can be left behind or lost.
                await ExecuteScalarAsync(conn, "PRAGMA journal_mode=DELETE", ct);
                await ExecuteAsync(conn, "VACUUM", ct);
            }
            DeleteSidecars(snapshotPath);

            BackupCounts counts;
            string schema;
            await using (var copy = OpenFileDb(snapshotPath, readOnly: true))
            {
                var conn = await OpenConnectionAsync(copy, ct);
                counts = await ReadCountsAsync(conn, ct);
                schema = await LatestMigrationAsync(conn, ct) ?? knownMigrations.LastOrDefault() ?? "";
            }

            var created = _time.GetUtcNow();
            var manifest = new BackupManifest(FormatVersion, _appVersion, created, schema,
                encrypted ? SecretsEncrypted : SecretsExcluded, includesSecretKey, counts);
            var zipPath = Path.Combine(tempDir, "archive.zip");
            await using (var zipStream = File.Create(zipPath))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                await WriteEntryAsync(zip, "manifest.json",
                    new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, JsonOptions))), ct);
                await using (var dbStream = File.OpenRead(snapshotPath))
                    await WriteEntryAsync(zip, "onearr.db", dbStream, ct);
                if (includesSecretKey)
                {
                    await using var keyStream = File.OpenRead(SecretKeyPath);
                    await WriteEntryAsync(zip, "secret.key", keyStream, ct);
                }
            }

            var suffix = reason == "pre-restore" ? "-pre-restore" : encrypted ? "-encrypted" : "";
            var name = UniqueName(schedule.Folder,
                $"{FilePrefix}{created:yyyyMMdd-HHmmss}{suffix}{(encrypted ? ".onearrbackup" : ".zip")}");
            var finalPath = Path.Combine(schedule.Folder, name);
            var stagingPath = Path.Combine(schedule.Folder, ".tmp-" + Guid.NewGuid().ToString("N"));
            if (encrypted)
            {
                var plain = await File.ReadAllBytesAsync(zipPath, ct);
                await File.WriteAllBytesAsync(stagingPath, BackupArchiveCrypto.Encrypt(plain, passphrase!), ct);
                CryptographicOperations.ZeroMemory(plain);
            }
            else
            {
                File.Copy(zipPath, stagingPath);
            }
            File.Move(stagingPath, finalPath);

            if (reason != "pre-restore")
            {
                await _settings.SetManyAsync(new Dictionary<string, string?>
                {
                    [SettingKeys.BackupLastSuccessUtc] = created.ToString("o"),
                    [SettingKeys.BackupLastError] = null,
                }, ct);
                PruneRetention(schedule.Folder, schedule.Retention);
            }
            var info = new BackupInfo(name, new FileInfo(finalPath).Length, created, manifest.SecretsMode,
                _appVersion, schema);
            _log.LogInformation("Backup {Name} created ({Mode}, {Reason})", name, manifest.SecretsMode, reason);
            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && reason != "pre-restore")
        {
            try { await _settings.SetAsync(SettingKeys.BackupLastError, ex.Message, CancellationToken.None); }
            catch { /* surfacing the original failure matters more */ }
            throw;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* temp cleanup is best-effort */ }
        }
    }

    /// <summary>Consistent snapshot of the live database via VACUUM INTO. Copying the live file
    /// would race writers and miss whatever is still in the write-ahead log.</summary>
    private async Task<IReadOnlyList<string>> SnapshotAsync(string snapshotPath, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var conn = await OpenConnectionAsync(db, ct);
        await ExecuteAsync(conn, "PRAGMA busy_timeout=10000", ct);
        await ExecuteAsync(conn, $"VACUUM INTO '{snapshotPath.Replace("'", "''")}'", ct);
        return db.Database.GetMigrations().ToList();
    }

    /// <summary>Removes every secret from the snapshot copy. Runs only on the copy, never the
    /// live database, and is followed by VACUUM so deleted values leave no trace in free pages.</summary>
    private static async Task ScrubSecretsAsync(DbConnection conn, CancellationToken ct)
    {
        if (await TableExistsAsync(conn, "Settings", ct))
            await ExecuteAsync(conn, $"DELETE FROM Settings WHERE {SecretSettingPredicate}", ct);
        if (await TableExistsAsync(conn, "Indexers", ct))
        {
            // The public-RSS marker is a protocol flag, not a credential; keeping it lets RSS
            // indexers work immediately after a restore. Everything else (Torznab keys and the
            // encrypted native-tracker blob, useless without secret.key) is blanked.
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Indexers SET ApiKey='' WHERE ApiKey <> @marker";
            AddParameter(cmd, "@marker", PublicRssClient.ProtocolMarker);
            await cmd.ExecuteNonQueryAsync(ct);
            await StripUrlUserinfoAsync(conn, "Indexers", ct);
        }
        if (await TableExistsAsync(conn, "DownloadClients", ct))
        {
            await ExecuteAsync(conn, "UPDATE DownloadClients SET Password=''", ct);
            await StripUrlUserinfoAsync(conn, "DownloadClients", ct);
        }
        if (await TableExistsAsync(conn, "DownloadJobs", ct) && await ColumnExistsAsync(conn, "DownloadJobs", "Link", ct))
            // Magnet links carry only an info hash. Http torrent links from private trackers
            // commonly embed a passkey, so they do not leave the machine.
            await ExecuteAsync(conn, "UPDATE DownloadJobs SET Link='' WHERE Link NOT LIKE 'magnet:%'", ct);
        // Diagnostic history can quote service URLs in error messages; it is not catalog data.
        if (await TableExistsAsync(conn, "JobHistories", ct))
            await ExecuteAsync(conn, "DELETE FROM JobHistories", ct);
    }

    private static async Task StripUrlUserinfoAsync(DbConnection conn, string table, CancellationToken ct)
    {
        var rows = new List<(long Id, string BaseUrl)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT Id, BaseUrl FROM {table}";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? "" : reader.GetString(1)));
        }
        foreach (var (id, baseUrl) in rows)
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.UserInfo)) continue;
            var clean = new UriBuilder(uri) { UserName = "", Password = "" }.Uri.ToString();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"UPDATE {table} SET BaseUrl=@url WHERE Id=@id";
            AddParameter(cmd, "@url", clean);
            AddParameter(cmd, "@id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>A database created with EnsureCreated has no migration history; its schema is the
    /// current model, so record every known migration as applied in the copy. Without this a
    /// backup could be rejected by restore as schema-unknown.</summary>
    private static async Task EnsureMigrationHistoryAsync(DbConnection conn, IReadOnlyList<string> knownMigrations, CancellationToken ct)
    {
        if (await TableExistsAsync(conn, "__EFMigrationsHistory", ct)) return;
        await ExecuteAsync(conn,
            "CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" TEXT NOT NULL CONSTRAINT \"PK___EFMigrationsHistory\" PRIMARY KEY, \"ProductVersion\" TEXT NOT NULL)", ct);
        foreach (var migration in knownMigrations)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES (@id, '10.0.0')";
            AddParameter(cmd, "@id", migration);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    // ------------------------------------------------------------------ list / delete

    public async Task<IReadOnlyList<BackupInfo>> ListBackupsAsync(CancellationToken ct = default)
    {
        var folder = (await GetScheduleAsync(ct)).Folder;
        if (!Directory.Exists(folder)) return [];
        var result = new List<BackupInfo>();
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(path);
            if (!IsBackupFileName(name)) continue;
            var file = new FileInfo(path);
            if (name.EndsWith(".onearrbackup", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new BackupInfo(name, file.Length, file.LastWriteTimeUtc, SecretsEncrypted, null, null));
                continue;
            }
            BackupManifest? manifest = null;
            try
            {
                using var zip = ZipFile.OpenRead(path);
                var entry = zip.GetEntry("manifest.json");
                if (entry is not null && entry.Length <= 1024 * 1024)
                {
                    using var reader = new StreamReader(entry.Open());
                    manifest = JsonSerializer.Deserialize<BackupManifest>(await reader.ReadToEndAsync(ct), JsonOptions);
                }
            }
            catch { /* an unreadable archive is listed with what the filesystem knows; restore validation decides */ }
            result.Add(new BackupInfo(name, file.Length,
                manifest?.CreatedUtc ?? file.LastWriteTimeUtc,
                manifest?.SecretsMode ?? SecretsExcluded, manifest?.AppVersion, manifest?.SchemaMigration));
        }
        return result.OrderByDescending(b => b.Name, StringComparer.Ordinal).ToList();
    }

    public async Task<string> ResolveBackupPathAsync(string name, CancellationToken ct = default)
    {
        if (!IsBackupFileName(name) || name != Path.GetFileName(name))
            throw new ArgumentException("Not a backup file name");
        var path = Path.Combine((await GetScheduleAsync(ct)).Folder, name);
        if (!File.Exists(path)) throw new ArgumentException("That backup no longer exists");
        return path;
    }

    public async Task DeleteBackupAsync(string name, CancellationToken ct = default)
    {
        var path = await ResolveBackupPathAsync(name, ct);
        File.Delete(path);
        _log.LogInformation("Backup {Name} deleted", name);
    }

    private static bool IsBackupFileName(string name) =>
        name.StartsWith(FilePrefix, StringComparison.Ordinal) &&
        (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith(".onearrbackup", StringComparison.OrdinalIgnoreCase));

    /// <summary>Keeps the newest N regular backups. Pre-restore safety backups and any file that
    /// is not one of ours are never pruned.</summary>
    private void PruneRetention(string folder, int retention)
    {
        try
        {
            var regular = Directory.EnumerateFiles(folder)
                .Select(Path.GetFileName)
                .Where(n => n is not null && IsBackupFileName(n) && !n.Contains("-pre-restore"))
                .OrderByDescending(n => n, StringComparer.Ordinal)
                .ToList();
            foreach (var old in regular.Skip(retention))
            {
                try
                {
                    File.Delete(Path.Combine(folder, old!));
                    _log.LogInformation("Backup {Name} pruned by retention (keep {Retention})", old, retention);
                }
                catch (Exception ex)
                {
                    _log.LogWarning("Could not prune backup {Name}: {Message}", old, ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("Backup retention prune failed: {Message}", ex.Message);
        }
    }

    private static string UniqueName(string folder, string name)
    {
        if (!File.Exists(Path.Combine(folder, name))) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 2; ; i++)
        {
            var candidate = $"{stem}-{i}{ext}";
            if (!File.Exists(Path.Combine(folder, candidate))) return candidate;
        }
    }

    // ------------------------------------------------------------------ restore preview

    public async Task<RestorePreview> PreviewRestoreFromFolderAsync(string name, string? passphrase, CancellationToken ct = default)
    {
        var path = await ResolveBackupPathAsync(name, ct);
        await using var stream = File.OpenRead(path);
        return await PreviewRestoreAsync(stream, passphrase, ct);
    }

    /// <summary>Validates an archive and stages its database for a later confirmed apply.
    /// Validation failure changes nothing: staging is cleared and the live database untouched.</summary>
    public async Task<RestorePreview> PreviewRestoreAsync(Stream archive, string? passphrase, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var bytes = await ReadCappedAsync(archive, MaxArchiveBytes, ct);
            var zipBytes = BackupArchiveCrypto.IsEncryptedArchive(bytes)
                ? BackupArchiveCrypto.Decrypt(bytes, passphrase)
                : bytes;
            var encrypted = !ReferenceEquals(zipBytes, bytes);

            BackupManifest manifest;
            byte[] database;
            byte[]? secretKey = null;
            try
            {
                using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
                var names = zip.Entries.Select(e => e.FullName).ToList();
                if (names.Any(n => n is not ("manifest.json" or "onearr.db" or "secret.key")) ||
                    !names.Contains("manifest.json") || !names.Contains("onearr.db"))
                    throw new ArgumentException("This is not a OneArr backup archive (unexpected contents)");
                var manifestEntry = zip.GetEntry("manifest.json")!;
                if (manifestEntry.Length > 1024 * 1024) throw new ArgumentException("Backup manifest is implausibly large");
                using (var reader = new StreamReader(manifestEntry.Open()))
                    manifest = JsonSerializer.Deserialize<BackupManifest>(await reader.ReadToEndAsync(ct), JsonOptions)
                        ?? throw new ArgumentException("Backup manifest could not be read");
                var dbEntry = zip.GetEntry("onearr.db")!;
                if (dbEntry.Length > MaxDatabaseBytes) throw new ArgumentException("Backup database is implausibly large");
                database = await ReadCappedAsync(dbEntry.Open(), MaxDatabaseBytes, ct);
                if (zip.GetEntry("secret.key") is { } keyEntry)
                {
                    if (keyEntry.Length > 4096) throw new ArgumentException("Backup key file is implausibly large");
                    secretKey = await ReadCappedAsync(keyEntry.Open(), 4096, ct);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                throw new ArgumentException("This file is not a readable OneArr backup archive. Nothing was changed.");
            }

            if (manifest.FormatVersion != FormatVersion)
                throw new ArgumentException($"Backup format version {manifest.FormatVersion} is not supported by this version of OneArr");
            if (manifest.SecretsMode is not (SecretsExcluded or SecretsEncrypted))
                throw new ArgumentException("Backup manifest does not say how secrets were handled; refusing to restore it");
            if (encrypted && manifest.SecretsMode != SecretsEncrypted)
                throw new ArgumentException("Backup manifest does not match its encryption; refusing to restore it");
            if (!encrypted && manifest.SecretsMode != SecretsExcluded)
                throw new ArgumentException("This backup claims to include secrets but is not encrypted; refusing to restore it");
            if (!encrypted && secretKey is not null)
                throw new ArgumentException("This unencrypted archive contains a key file; refusing to restore it");

            // Stage, then validate the staged database itself (integrity, schema, counts).
            if (Directory.Exists(StagingDir)) Directory.Delete(StagingDir, recursive: true);
            Directory.CreateDirectory(StagingDir);
            var stagedDb = Path.Combine(StagingDir, "onearr.db");
            await File.WriteAllBytesAsync(stagedDb, database, ct);
            if (secretKey is not null)
            {
                var stagedKey = Path.Combine(StagingDir, "secret.key");
                await File.WriteAllBytesAsync(stagedKey, secretKey, ct);
                RestrictPermissions(stagedKey);
            }
            var (archiveCounts, schema) = await ValidateStagedDbAsync(stagedDb, ct);
            if (!string.IsNullOrEmpty(manifest.SchemaMigration) && manifest.SchemaMigration != schema)
                throw new ArgumentException("Backup manifest and database disagree about the schema version; refusing to restore it");

            var stagingId = Convert.ToHexString(SHA256.HashData(database)).ToLowerInvariant();
            var staging = new StagingRecord(stagingId, manifest.SecretsMode, schema, secretKey is not null);
            await File.WriteAllTextAsync(Path.Combine(StagingDir, "staging.json"),
                JsonSerializer.Serialize(staging, JsonOptions), ct);

            BackupCounts current;
            await using (var db = await _db.CreateDbContextAsync(ct))
            {
                var conn = await OpenConnectionAsync(db, ct);
                current = await ReadCountsAsync(conn, ct);
            }
            var warnings = BuildWarnings(manifest, schema, await KnownMigrationsAsync(ct));
            return new RestorePreview(stagingId, manifest.SecretsMode, manifest.AppVersion, manifest.CreatedUtc,
                schema, archiveCounts, current, warnings);
        }
        catch
        {
            try { if (Directory.Exists(StagingDir)) Directory.Delete(StagingDir, recursive: true); } catch { /* best-effort */ }
            throw;
        }
        finally { _gate.Release(); }
    }

    private List<string> BuildWarnings(BackupManifest manifest, string schema, IReadOnlyList<string> knownMigrations)
    {
        var warnings = new List<string>();
        if (manifest.SecretsMode == SecretsExcluded)
            warnings.Add("Secrets are not in this backup. Secrets already on this install that still match " +
                "(administrator password, TMDb key, indexer keys, download-client passwords, webhook) are kept; " +
                "anything else must be re-entered after the restore. Native tracker credentials cannot be carried over.");
        else
            warnings.Add("This encrypted backup includes secrets and the key file: the administrator password, " +
                "API keys, client passwords and tracker credentials from the backup replace the current ones.");
        if (knownMigrations.Count > 0 && schema != knownMigrations[^1])
            warnings.Add("This backup was made with an older database schema; it is upgraded automatically on restart.");
        warnings.Add("Automatic grabbing and automatic importing are switched off by the restore and dry-run " +
            "import is switched on. Check folder paths and clients, then re-enable automation deliberately.");
        warnings.Add("Folder paths in the backup are restored exactly as they were; check they exist on this machine.");
        warnings.Add("The restore takes effect when OneArr restarts. A safety backup of the current state is " +
            "taken first, and the current database file is kept beside the restored one, never deleted.");
        return warnings;
    }

    public sealed record StagingRecord(string StagingId, string SecretsMode, string SchemaMigration, bool HasSecretKey);

    /// <summary>Integrity, schema compatibility and counts for a staged database file.
    /// A schema newer than this build (unknown migration) is rejected: downgrading is not safe.</summary>
    private async Task<(BackupCounts Counts, string Schema)> ValidateStagedDbAsync(string path, CancellationToken ct)
    {
        var header = new byte[16];
        await using (var stream = File.OpenRead(path))
        {
            if (await stream.ReadAsync(header, ct) < 16 ||
                Encoding.ASCII.GetString(header) != "SQLite format 3\0")
                throw new ArgumentException("The backup database is not a SQLite database. Nothing was changed.");
        }
        await using var copy = OpenFileDb(path, readOnly: true);
        DbConnection conn;
        string? integrity;
        try
        {
            conn = await OpenConnectionAsync(copy, ct);
            integrity = await ExecuteScalarAsync(conn, "PRAGMA integrity_check", ct) as string;
        }
        catch (DbException)
        {
            throw new ArgumentException("The backup database could not be read. Nothing was changed.");
        }
        if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The backup database failed its integrity check. Nothing was changed.");
        foreach (var required in new[] { "MediaItems", "Settings", "QualityProfiles" })
            if (!await TableExistsAsync(conn, required, ct))
                throw new ArgumentException($"The backup database is missing the {required} table; it is not a OneArr database. Nothing was changed.");
        var schema = await LatestMigrationAsync(conn, ct)
            ?? throw new ArgumentException("The backup database has no schema version; refusing to restore it. Nothing was changed.");
        var known = await KnownMigrationsAsync(ct);
        if (!known.Contains(schema))
            throw new ArgumentException("This backup was made by a newer version of OneArr (unknown database schema). " +
                "Update OneArr first; restoring it here could corrupt the catalog. Nothing was changed.");
        return (await ReadCountsAsync(conn, ct), schema);
    }

    private async Task<IReadOnlyList<string>> KnownMigrationsAsync(CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        return db.Database.GetMigrations().ToList();
    }

    // ------------------------------------------------------------------ restore apply

    /// <summary>Revalidates the staged archive, takes a safety backup of the current state, and
    /// stages the restored database for the startup swap. The live database is not touched here.</summary>
    public async Task<string> ApplyRestoreAsync(string stagingId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var stagingPath = Path.Combine(StagingDir, "staging.json");
            var stagedDb = Path.Combine(StagingDir, "onearr.db");
            if (!File.Exists(stagingPath) || !File.Exists(stagedDb))
                throw new ArgumentException("No restore is staged. Preview the backup again, then confirm.");
            var staging = JsonSerializer.Deserialize<StagingRecord>(
                await File.ReadAllTextAsync(stagingPath, ct), JsonOptions)
                ?? throw new ArgumentException("Staged restore could not be read. Preview the backup again.");
            if (!string.Equals(staging.StagingId, stagingId, StringComparison.Ordinal))
                throw new ArgumentException("The staged restore does not match the preview. Preview the backup again, then confirm.");
            var actualHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(stagedDb, ct))).ToLowerInvariant();
            if (actualHash != staging.StagingId)
                throw new ArgumentException("The staged backup changed since preview. Preview it again, then confirm.");
            // Full revalidation at apply time, not just the hash.
            await ValidateStagedDbAsync(stagedDb, ct);

            // Safety backup of the current state first; if it cannot be written, the restore stops.
            var safety = await CreateBackupCoreAsync(null, "pre-restore", ct);

            var pendingTmp = PendingDbPath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.Copy(stagedDb, pendingTmp);
            try
            {
                await using (var pending = OpenFileDb(pendingTmp, readOnly: false))
                {
                    var conn = await OpenConnectionAsync(pending, ct);
                    await ExecuteAsync(conn, "PRAGMA secure_delete=ON", ct);
                    if (staging.SecretsMode == SecretsExcluded)
                        await CarryOverCurrentSecretsAsync(conn, ct);
                    await ForceAutomationOffAsync(conn, ct);
                    await ExecuteScalarAsync(conn, "PRAGMA journal_mode=DELETE", ct);
                    await ExecuteAsync(conn, "VACUUM", ct);
                }
                DeleteSidecars(pendingTmp);
                File.Move(pendingTmp, PendingDbPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(pendingTmp)) File.Delete(pendingTmp); } catch { /* best-effort */ }
                DeleteSidecars(pendingTmp);
            }

            if (staging.HasSecretKey)
            {
                File.Copy(Path.Combine(StagingDir, "secret.key"), PendingSecretKeyPath, overwrite: true);
                RestrictPermissions(PendingSecretKeyPath);
            }
            else if (File.Exists(PendingSecretKeyPath))
            {
                File.Delete(PendingSecretKeyPath);
            }
            // Marker last: its presence is what triggers the startup swap, so a crash before
            // this point leaves the live database exactly as it was.
            var markerTmp = PendingMarkerPath + ".tmp";
            await File.WriteAllTextAsync(markerTmp, JsonSerializer.Serialize(new
            {
                stagedUtc = _time.GetUtcNow(),
                secretsMode = staging.SecretsMode,
                schemaMigration = staging.SchemaMigration,
                safetyBackup = safety.Name,
            }, JsonOptions), ct);
            File.Move(markerTmp, PendingMarkerPath, overwrite: true);
            try { Directory.Delete(StagingDir, recursive: true); } catch { /* best-effort */ }
            _log.LogInformation("Restore staged ({Mode}); safety backup {Safety}. Restart required.",
                staging.SecretsMode, safety.Name);
            return $"Restore staged. Safety backup {safety.Name} was taken first. " +
                   "Restart OneArr to finish; the current database file is kept beside the restored one.";
        }
        finally { _gate.Release(); }
    }

    public void CancelPendingRestore()
    {
        foreach (var path in new[] { PendingMarkerPath, PendingDbPath, PendingSecretKeyPath })
            if (File.Exists(path)) File.Delete(path);
        DeleteSidecars(PendingDbPath);
        _log.LogInformation("Pending restore cancelled");
    }

    /// <summary>Carries this install's secrets into a secrets-excluded restore, matched strictly:
    /// settings by key; indexers/clients by id AND name AND base URL, or a unique name+URL match.
    /// A same-id row that is actually a different service never receives the secret.</summary>
    private async Task CarryOverCurrentSecretsAsync(DbConnection pending, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var live = await OpenConnectionAsync(db, ct);
        if (await TableExistsAsync(pending, "Settings", ct) && await TableExistsAsync(live, "Settings", ct))
        {
            var secrets = new List<(string Key, string Value)>();
            await using (var cmd = live.CreateCommand())
            {
                cmd.CommandText = $"SELECT Key, Value FROM Settings WHERE {SecretSettingPredicate}";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) secrets.Add((reader.GetString(0), reader.GetString(1)));
            }
            foreach (var (key, value) in secrets)
            {
                await using var cmd = pending.CreateCommand();
                cmd.CommandText = "INSERT INTO Settings (Key, Value) VALUES (@key, @value) " +
                                  "ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
                AddParameter(cmd, "@key", key);
                AddParameter(cmd, "@value", value);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        await CarryOverServiceSecretsAsync(live, pending, "Indexers", "ApiKey", ct);
        await CarryOverServiceSecretsAsync(live, pending, "DownloadClients", "Password", ct);
    }

    private static async Task CarryOverServiceSecretsAsync(DbConnection live, DbConnection pending,
        string table, string secretColumn, CancellationToken ct)
    {
        if (!await TableExistsAsync(live, table, ct) || !await TableExistsAsync(pending, table, ct)) return;
        var current = await ReadServiceRowsAsync(live, table, secretColumn, ct);
        var restored = await ReadServiceRowsAsync(pending, table, secretColumn, ct);
        foreach (var row in restored.Where(r => string.IsNullOrEmpty(r.Secret)))
        {
            var match = current.FirstOrDefault(c =>
                            c.Id == row.Id && SameService(c, row) && !string.IsNullOrEmpty(c.Secret))
                        ?? (current.Where(c => SameService(c, row) && !string.IsNullOrEmpty(c.Secret))
                            .Take(2).ToList() is [var only] ? only : null);
            if (match is null) continue;
            await using var cmd = pending.CreateCommand();
            cmd.CommandText = $"UPDATE {table} SET {secretColumn}=@secret WHERE Id=@id";
            AddParameter(cmd, "@secret", match.Secret);
            AddParameter(cmd, "@id", row.Id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private sealed record ServiceRow(long Id, string Name, string BaseUrl, string Secret);

    private static bool SameService(ServiceRow a, ServiceRow b) =>
        string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(NormalizeUrl(a.BaseUrl), NormalizeUrl(b.BaseUrl), StringComparison.OrdinalIgnoreCase);

    // A scrubbed backup has URL userinfo stripped, so compare without it or the download
    // client's own password would fail to carry over to its restored row.
    private static string NormalizeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? new UriBuilder(uri) { UserName = "", Password = "" }.Uri.ToString().TrimEnd('/')
            : url.TrimEnd('/');

    private static async Task<List<ServiceRow>> ReadServiceRowsAsync(DbConnection conn, string table,
        string secretColumn, CancellationToken ct)
    {
        var rows = new List<ServiceRow>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT Id, Name, BaseUrl, {secretColumn} FROM {table}";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new ServiceRow(reader.GetInt64(0),
                reader.IsDBNull(1) ? "" : reader.GetString(1),
                reader.IsDBNull(2) ? "" : reader.GetString(2),
                reader.IsDBNull(3) ? "" : reader.GetString(3)));
        return rows;
    }

    private static async Task ForceAutomationOffAsync(DbConnection pending, CancellationToken ct)
    {
        if (!await TableExistsAsync(pending, "Settings", ct)) return;
        foreach (var (key, value) in new[]
                 {
                     (SettingKeys.AutomaticGrab, "False"),
                     (SettingKeys.AutomaticImport, "False"),
                     (SettingKeys.DryRunImport, "True"),
                     // A restored queue must not start encoding unasked on the new machine.
                     (SettingKeys.ReencoderQueuePaused, "True"),
                 })
        {
            await using var cmd = pending.CreateCommand();
            cmd.CommandText = "INSERT INTO Settings (Key, Value) VALUES (@key, @value) " +
                              "ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
            AddParameter(cmd, "@key", key);
            AddParameter(cmd, "@value", value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    // ------------------------------------------------------------------ startup swap

    /// <summary>Called once at startup, under the instance lock and before migrations or the
    /// secret key are loaded. Swaps a staged restore into place, renaming the replaced database
    /// and key aside (never deleting them). Returns a description, or null when nothing staged.</summary>
    public static string? ApplyPendingRestore(string configDir, string databasePath)
    {
        var marker = Path.Combine(configDir, "restore-pending.json");
        if (!File.Exists(marker)) return null;
        var pendingDb = Path.Combine(configDir, "restore-pending.db");
        var pendingKey = Path.Combine(configDir, "restore-pending.secretkey");
        if (!File.Exists(pendingDb))
        {
            File.Delete(marker);
            if (File.Exists(pendingKey)) File.Delete(pendingKey);
            return "A staged restore was incomplete and was discarded; the current database was kept.";
        }
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        var keptDb = databasePath + ".pre-restore-" + stamp;
        var movedOld = false;
        try
        {
            if (File.Exists(databasePath))
            {
                File.Move(databasePath, keptDb);
                movedOld = true;
                // Keep the write-ahead log with the database it belongs to.
                if (File.Exists(databasePath + "-wal")) File.Move(databasePath + "-wal", keptDb + "-wal");
                if (File.Exists(databasePath + "-shm")) File.Delete(databasePath + "-shm");
            }
            File.Move(pendingDb, databasePath);
            DeleteSidecars(pendingDb);
        }
        catch
        {
            // Roll back to the pre-restore database rather than start on a half-swapped state.
            if (movedOld && !File.Exists(databasePath) && File.Exists(keptDb))
            {
                File.Move(keptDb, databasePath);
                if (File.Exists(keptDb + "-wal")) File.Move(keptDb + "-wal", databasePath + "-wal");
            }
            throw;
        }
        string? keptKey = null;
        if (File.Exists(pendingKey))
        {
            var secretKey = Path.Combine(configDir, "secret.key");
            if (File.Exists(secretKey))
            {
                keptKey = secretKey + ".pre-restore-" + stamp;
                File.Move(secretKey, keptKey);
            }
            File.Move(pendingKey, secretKey);
            RestrictPermissions(secretKey);
        }
        File.Delete(marker);
        return $"Restored database applied. Previous database kept at {keptDb}" +
               (keptKey is null ? "." : $"; previous key kept at {keptKey}.");
    }

    // ------------------------------------------------------------------ helpers

    private static OneArrDbContext OpenFileDb(string path, bool readOnly) =>
        new(new DbContextOptionsBuilder<OneArrDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False{(readOnly ? ";Mode=ReadOnly" : "")}")
            .Options);

    private static async Task<DbConnection> OpenConnectionAsync(OneArrDbContext db, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        return conn;
    }

    private static async Task ExecuteAsync(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> ExecuteScalarAsync(DbConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync(ct);
    }

    private static void AddParameter(DbCommand cmd, string name, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }

    private static async Task<bool> TableExistsAsync(DbConnection conn, string table, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name";
        AddParameter(cmd, "@name", table);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    private static async Task<bool> ColumnExistsAsync(DbConnection conn, string table, string column, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static async Task<string?> LatestMigrationAsync(DbConnection conn, CancellationToken ct)
    {
        if (!await TableExistsAsync(conn, "__EFMigrationsHistory", ct)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MigrationId FROM \"__EFMigrationsHistory\" ORDER BY MigrationId DESC LIMIT 1";
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<BackupCounts> ReadCountsAsync(DbConnection conn, CancellationToken ct)
    {
        async Task<int> Count(string table) =>
            await TableExistsAsync(conn, table, ct)
                ? Convert.ToInt32(await ExecuteScalarAsync(conn, $"SELECT COUNT(*) FROM \"{table}\"", ct))
                : 0;
        return new BackupCounts(
            await Count("MediaItems"), await Count("QualityProfiles"), await Count("LibraryRoots"),
            await Count("Settings"), await Count("Indexers"), await Count("DownloadClients"));
    }

    private static async Task WriteEntryAsync(ZipArchive zip, string name, Stream content, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var entryStream = entry.Open();
        await content.CopyToAsync(entryStream, ct);
    }

    private static async Task<byte[]> ReadCappedAsync(Stream stream, long cap, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (memory.Length + read > cap)
                throw new ArgumentException("Backup archive is implausibly large; refusing to read it");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private static void DeleteSidecars(string dbPath)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { /* best-effort */ }
        }
    }

    private static void RestrictPermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static int ParseInt(string? stored, int fallback, int min, int max) =>
        int.TryParse(stored, out var value) ? Math.Clamp(value, min, max) : fallback;
}
