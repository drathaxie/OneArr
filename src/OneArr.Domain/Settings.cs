namespace OneArr.Domain;

public static class SettingKeys
{
    public const string AdminPasswordHash = "auth.passwordHash";
    /// <summary>JSON written by the last complete library apply. Automatic grabbing reads it.</summary>
    public const string LibraryReviewState = "library.reviewState";
    public const string TmdbApiKey = "tmdb.apiKey";
    public const string AutomaticGrab = "automation.grab";
    /// <summary>Independent, explicit opt-in for completed-download imports.
    /// Missing or invalid value MUST fail closed. Manual import approval is unchanged.</summary>
    public const string AutomaticImport = "automation.importCompleted";
    public const string DryRunImport = "import.dryRun";
    /// <summary>Explicit opt-in to use safe naming templates in confirmed manual imports.
    /// Background import remains dry-run only, independently of this setting.</summary>
    public const string RenameOnImport = "import.renameOnApply";
    public const string MovieNamingTemplate = "import.naming.movie";
    public const string SeriesNamingTemplate = "import.naming.series";
    public const string TorrentRoot = "paths.torrents";
    public const string MediaRoot = "paths.media";
    /// <summary>Folder that receives files replaced by an upgrade. Must be on the same drive as the library. Unset: no upgrades.</summary>
    public const string RecycleBin = "paths.recycleBin";
    /// <summary>Webhook for notifications (Discord or any JSON endpoint). Secret: never returned by the API.</summary>
    public const string NotifyWebhook = "notify.webhook";
    public const string NotifyOnGrab = "notify.onGrab";
    public const string NotifyOnImport = "notify.onImport";
    public const string NotifyOnFailure = "notify.onFailure";
    /// <summary>Per-type default root folders for the Add dialog. When one is unset, adds for that type require an explicit folder; they never fall back to the shared MediaRoot.</summary>
    public const string DefaultMovieRoot = "media.defaultRoot.movie";
    public const string DefaultSeriesRoot = "media.defaultRoot.series";
    /// <summary>Per-type default quality profile ids for the Add dialog, stored as the profile id string.</summary>
    public const string DefaultMovieProfile = "profile.default.movie";
    public const string DefaultSeriesProfile = "profile.default.series";
    /// <summary>Scheduled backups. Default on: a daily scrubbed backup (secrets excluded) in the
    /// config folder's backups subfolder, keeping the newest few. Scheduled backups are never
    /// passphrase-encrypted, because the passphrase would have to be stored to use it.</summary>
    public const string BackupEnabled = "backup.enabled";
    public const string BackupIntervalHours = "backup.intervalHours";
    public const string BackupRetention = "backup.retention";
    /// <summary>Absolute folder for backup archives. Unset: a "backups" folder beside the database.</summary>
    public const string BackupFolder = "backup.folder";
    public const string BackupLastSuccessUtc = "backup.lastSuccessUtc";
    /// <summary>When scheduled backups were first seen enabled. The first scheduled backup is due
    /// one interval after this (or after the last success, whichever is later), so a fresh install
    /// does not write a backup unasked minutes after first start.</summary>
    public const string BackupScheduleBaselineUtc = "backup.scheduleBaselineUtc";
    public const string BackupLastError = "backup.lastError";
    /// <summary>Days a quarantined duplicate is held before the retention purge hard-deletes it.
    /// Unset means the default (30). 0 disables the purge: quarantined files are kept until undone.</summary>
    public const string QuarantineRetentionDays = "duplicates.quarantineRetentionDays";
    /// <summary>Folder holding ffmpeg/ffprobe, or the ffmpeg binary itself. Set by the operator
    /// in Settings &gt; Media Probing, and recorded automatically after a downloaded install.
    /// Unset: PATH, then the app-managed tools folder beside the database.</summary>
    public const string FfmpegPath = "tools.ffmpegPath";
    /// <summary>The single global re-encoder rule as JSON (see ReencoderService). Unset: defaults.</summary>
    public const string ReencoderRule = "reencoder.rule";
    /// <summary>Queue-wide re-encoder pause. Missing/invalid fails open to not-paused only in the
    /// sense that no encode starts without an operator-enqueued job; pausing is explicit.</summary>
    public const string ReencoderQueuePaused = "reencoder.queuePaused";
    /// <summary>Last test-encode result per encoder as JSON, so a listed-but-unusable encoder
    /// (e.g. NVENC with no GPU) stays reported as not usable across restarts.</summary>
    public const string ReencoderEncoderTests = "reencoder.encoderTests";
}
