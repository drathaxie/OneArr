namespace OneArr.Domain;

public enum MediaType { Movie = 1, Series = 2 }

public enum DownloadStatus { Queued = 0, Downloading = 1, Completed = 2, Imported = 3, Failed = 4, Unknown = 5, Missing = 6 }

public enum ImportAction { DryRun = 0, Hardlink = 1, Copy = 2, Skipped = 3, Failed = 4, Deferred = 5,
    /// <summary>The file was imported into the library but matched no episode, so no episode was
    /// marked available. The job stays visibly unresolved instead of reporting fully imported.</summary>
    Unmatched = 6,
    /// <summary>An older file replaced by an upgrade was moved to the recycle bin (or moved back after a failed import).</summary>
    Recycled = 7 }

/// <summary>Movie or series. Identity is (MediaType, Provider, ProviderId) so IDs never collide across media types.</summary>
public class MediaItem
{
    public int Id { get; set; }
    public MediaType MediaType { get; set; }
    public string Provider { get; set; } = "tmdb";
    public string ProviderId { get; set; } = "";
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public string? Overview { get; set; }
    public string? PosterPath { get; set; }
    public bool Monitored { get; set; } = true;
    public int QualityProfileId { get; set; }
    public QualityProfile? QualityProfile { get; set; }
    public string RootFolder { get; set; } = "";
    public bool HasFile { get; set; }
    /// <summary>Path exactly as the migrated application stored it (may be a Linux container path). Never used as a Windows path directly.</summary>
    public string? LegacyPath { get; set; }
    public string? LegacySource { get; set; }
    /// <summary>Set when a complete library scan has checked this item. Null for items that existed before reconciliation.</summary>
    public DateTimeOffset? LibraryReviewedUtc { get; set; }
    /// <summary>When the title and episode list were last fetched from TMDb. Null means never since this field existed.</summary>
    public DateTimeOffset? MetadataRefreshedUtc { get; set; }
    /// <summary>TVmaze show id, found from the TVDB/IMDb id TMDb reports. Used only for exact air times.</summary>
    public int? TvmazeId { get; set; }
    /// <summary>Series only: anime releases are numbered absolutely ("Show - 1120") and are searched that way too. Default off.</summary>
    public bool IsAnime { get; set; }
    /// <summary>Other names the title is released under (from TMDb), one per line. Used only to match release names.</summary>
    public string? AlternateTitles { get; set; }
    /// <summary>Movies: earliest theatrical, digital and physical release dates across countries (TMDb).</summary>
    public DateOnly? TheatricalReleaseDate { get; set; }
    public DateOnly? DigitalReleaseDate { get; set; }
    public DateOnly? PhysicalReleaseDate { get; set; }

    public IReadOnlyList<string> AlternateTitleList() =>
        string.IsNullOrWhiteSpace(AlternateTitles) ? [] : AlternateTitles.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Days after a cinema release before a movie with no digital or physical date is treated as available.</summary>
    public const int TheatricalWindowDays = 90;

    /// <summary>
    /// Whether a movie can be expected to have proper (non-cam) releases: a digital or physical release has happened, or the
    /// cinema release was over <see cref="TheatricalWindowDays"/> days ago. With no dates at all it is treated as available,
    /// as before. Manual searches are never blocked by this.
    /// </summary>
    public static bool MovieAvailable(DateOnly? theatrical, DateOnly? digital, DateOnly? physical, DateOnly today)
    {
        if (digital is not null || physical is not null)
            return (digital is DateOnly d && d <= today) || (physical is DateOnly p && p <= today);
        if (theatrical is DateOnly t) return t.AddDays(TheatricalWindowDays) <= today;
        return true;
    }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<Season> Seasons { get; set; } = new();
    public List<Episode> Episodes { get; set; } = new();
}

public class Season
{
    public int Id { get; set; }
    public int MediaItemId { get; set; }
    public int SeasonNumber { get; set; }
    public bool Monitored { get; set; } = true;
    public List<Episode> Episodes { get; set; } = new();
}

public class Episode
{
    public int Id { get; set; }
    public int MediaItemId { get; set; }
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public string Provider { get; set; } = "tmdb";
    public string ProviderId { get; set; } = "";
    public string Title { get; set; } = "";
    public DateOnly? AirDate { get; set; }
    /// <summary>Position counting every regular (non-special) episode in order: S01E01 is 1. Used to match anime releases.</summary>
    public int? AbsoluteNumber { get; set; }
    /// <summary>Exact first-air moment from TVmaze, when it agrees with <see cref="AirDate"/>. Null means only the date is known.</summary>
    public DateTimeOffset? AirDateUtc { get; set; }
    public bool Monitored { get; set; } = true;
    public bool HasFile { get; set; }

    /// <summary>
    /// Whether the episode has aired. With an exact air time that moment must have passed; with a date only, the date must be
    /// today or earlier (UTC), as before.
    /// </summary>
    public static bool HasAired(DateOnly? airDate, DateTimeOffset? airDateUtc, DateTimeOffset now) =>
        airDateUtc is DateTimeOffset exact ? exact <= now : airDate is DateOnly d && d <= DateOnly.FromDateTime(now.UtcDateTime);
}

public class QualityProfile
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Lowest acceptable resolution (720, 1080, 2160).</summary>
    public int MinResolution { get; set; } = 720;
    /// <summary>Resolution at which upgrades stop being sought.</summary>
    public int CutoffResolution { get; set; } = 1080;
    public bool AllowWebSources { get; set; } = true;
    /// <summary>Comma-separated sources allowed (bluray, remux, webdl, webrip, hdtv). Empty means all, subject to AllowWebSources.
    /// "bluray" is an encode and "remux" the untouched disc stream, so remuxes can be excluded on their own.</summary>
    public string? AllowedSources { get; set; }
    /// <summary>Size limits in MB per movie or per episode. 0 means no limit. Season packs are not size-checked.</summary>
    public int MinSizeMb { get; set; }
    public int MaxSizeMb { get; set; }
    /// <summary>Comma-separated words. A release must contain at least one MustContain word (when any are set), must contain
    /// no MustNotContain word, and is ranked higher for each PreferredWords match. Case-insensitive, whole words.</summary>
    public string? MustContain { get; set; }
    public string? MustNotContain { get; set; }
    public string? PreferredWords { get; set; }
    /// <summary>
    /// Opt-in: search for better releases of items that already have a file (below the cutoff, or a PROPER/REPACK of the same
    /// quality), and replace the old file after the new one imports. The old file is moved to the recycle bin, never deleted.
    /// Needs a recycle bin folder in Settings. Default off.
    /// </summary>
    public bool UpgradesAllowed { get; set; }

    public static IReadOnlyList<string> Words(string? csv) =>
        string.IsNullOrWhiteSpace(csv) ? [] : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public class IndexerConfig
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    /// <summary>Server-side only. Never returned by the API.</summary>
    public string ApiKey { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Whether this indexer is used for movie searches. Default true.</summary>
    public bool MoviesEnabled { get; set; } = true;
    /// <summary>Whether this indexer is used for TV searches. Default true.</summary>
    public bool TvEnabled { get; set; } = true;
    /// <summary>Search order: LOWER values are tried first; ties break by Id. Default 0 preserves Id order.</summary>
    public int Priority { get; set; } = 0;
    /// <summary>Opt-in: poll this indexer's recent-releases feed and grab wanted items from it. Default off.</summary>
    public bool RssSync { get; set; }
}

/// <summary>Diagnostic status from the last connection test of one indexer. Written only by
/// connection tests, never by searches, so a failed search cannot masquerade as a failed test.</summary>
public class IndexerHealth
{
    public int IndexerId { get; set; }
    public DateTimeOffset? LastTestedAt { get; set; }
    /// <summary>Healthy or Failed from the last test; null when never tested. Disabled is derived at read time.</summary>
    public string? LastStatus { get; set; }
    /// <summary>Sanitized failure reason from the last failed test; null when the last test passed.</summary>
    public string? LastError { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class DownloadClientConfig
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Username { get; set; } = "";
    /// <summary>Server-side only. Never returned by the API.</summary>
    public string Password { get; set; } = "";
    public string MovieCategory { get; set; } = "onearr-movies";
    public string TvCategory { get; set; } = "onearr-tv";
    public bool Enabled { get; set; } = true;
}

public class DownloadJob
{
    public int Id { get; set; }
    public int? MediaItemId { get; set; }
    public int? EpisodeId { get; set; }
    public MediaType MediaType { get; set; }
    public string ReleaseTitle { get; set; } = "";
    public string Link { get; set; } = "";
    /// <summary>Correlation key from the download client (torrent info hash), used to detect duplicates and match queue items.</summary>
    public string? Hash { get; set; }
    public string Category { get; set; } = "";
    /// <summary>Owning download client. NULL for jobs created before client tracking: those are matched
    /// conservatively (hash preferred; name only when unique across all clients) and are only marked
    /// missing when no reachable enabled client reports them.</summary>
    public int? DownloadClientId { get; set; }
    /// <summary>Client display name, denormalized at grab time so a job still names its client if the
    /// client row is later deleted.</summary>
    public string ClientName { get; set; } = "";
    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public double Progress { get; set; }
    public string ClientState { get; set; } = "";
    /// <summary>Live transfer rate in bytes per second as last reported by the owning client, 0 when unknown.</summary>
    public long DownloadSpeedBps { get; set; }
    /// <summary>ETA in seconds as last reported by the owning client, -1 when the client reports none.</summary>
    public long EtaSeconds { get; set; } = -1;
    public string? ContentPath { get; set; }
    public string? Error { get; set; }
    /// <summary>True when Status == Failed because an import failed (operator-retryable). False for
    /// download-side failures, which keep polling the client so recovery is possible.</summary>
    public bool ImportFailed { get; set; }
    /// <summary>Why automatic import last held this completed job, in plain words. Null when it was not held.</summary>
    public string? ImportHoldReason { get; set; }
    /// <summary>When automatic import last inspected this job.</summary>
    public DateTimeOffset? ImportCheckedAt { get; set; }
    /// <summary>Last time the owning client (or any client, for legacy jobs) reported this job.</summary>
    public DateTimeOffset? LastSeenAt { get; set; }
    /// <summary>First time the job entered Completed. NULL for jobs completed before this was tracked.</summary>
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>True when this release was blocklisted. The job is no longer polled; the torrent itself is never touched.</summary>
    public bool Blocklisted { get; set; }
    /// <summary>The status last considered for notifications, so each change is announced once. Null for a new grab.</summary>
    public DownloadStatus? NotifiedStatus { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A library file or folder the scan skips: not matched, not linked, not counted as unmatched. Disk is never touched.</summary>
public class LibraryIgnore
{
    public int Id { get; set; }
    public string Path { get; set; } = "";
    /// <summary>Path key (case-folded on Windows). A folder entry also covers everything below it.</summary>
    public string PathKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A release that must not be grabbed again, by info hash and by exact title.</summary>
public class BlocklistEntry
{
    public int Id { get; set; }
    public int? MediaItemId { get; set; }
    public int? EpisodeId { get; set; }
    public string ReleaseTitle { get; set; } = "";
    public string? InfoHash { get; set; }
    public string Reason { get; set; } = "";
    public int? DownloadJobId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Per-client reachability, upserted on every queue sync. This is what distinguishes "the
/// client is down" from "the download is missing": a job is never marked missing because its client
/// could not be reached.</summary>
public class DownloadClientHealth
{
    public int DownloadClientId { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    /// <summary>Last sync error for this client, if the most recent poll failed. NULL when healthy.</summary>
    public string? LastError { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A stored import preview: the plans a later apply must match exactly. The fingerprint
/// covers every planned file's source path, size, and last-write time plus its destination, so any
/// material change between preview and apply is caught and the apply is refused.</summary>
public class ImportPreview
{
    public int Id { get; set; }
    public int DownloadJobId { get; set; }
    public string Fingerprint { get; set; } = "";
    /// <summary>JSON array of ImportPlanDto (see DownloadService). Stored, not recomputed, so the
    /// apply step can show exactly what was previewed.</summary>
    public string PlansJson { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class ImportRecord
{
    public int Id { get; set; }
    public int? DownloadJobId { get; set; }
    public string SourcePath { get; set; } = "";
    public string DestinationPath { get; set; } = "";
    public ImportAction Action { get; set; }
    public bool Success { get; set; }
    public string? Message { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class FileRecord
{
    public int Id { get; set; }
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset ScannedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class JobHistory
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public bool Success { get; set; }
    public string? Message { get; set; }
}

/// <summary>Key/value application settings (TMDb key, admin password hash, flags).</summary>
public class AppSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public enum SearchOutcome { None = 0, Grabbed = 1, NoAcceptableRelease = 2, IndexerError = 3, DownloadClientError = 4, SkippedActiveDownload = 5, Rejected = 6, SkippedMissingDownload = 7 }

/// <summary>
/// Persistent per-item search state, so restarts keep backoff and never re-search an item before its next attempt is due.
/// ItemKey is "movie:{id}" or "episode:{id}", which keeps movie and episode keys from colliding.
/// </summary>
public class SearchAttempt
{
    public int Id { get; set; }
    public string ItemKey { get; set; } = "";
    public int MediaItemId { get; set; }
    public int? EpisodeId { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public int ConsecutiveFailures { get; set; }
    public SearchOutcome LastOutcome { get; set; }
    public string? LastMessage { get; set; }
}

public enum LibraryRootState { Unknown = 0, Accessible = 1, Unavailable = 2, Invalid = 3 }

/// <summary>Present and Missing are verified facts. Inaccessible means the folder is offline. Unknown means the disk could not be read to decide.</summary>
public enum MediaFileStatus { Present = 0, Missing = 1, Inaccessible = 2, Unknown = 3,
    /// <summary>Replaced by an upgrade and moved to the recycle bin. Kept as a record; never counted as present.</summary>
    Recycled = 4,
    /// <summary>Removed as a duplicate and moved to quarantine (the recycle bin folder). The row keeps its
    /// original path so undo knows where the file belongs; never counted as present. See QuarantinedFile.</summary>
    Quarantined = 5 }

/// <summary>A folder OneArr scans for existing media. A media type can have several roots.</summary>
public class LibraryRoot
{
    public int Id { get; set; }
    public MediaType MediaType { get; set; }
    public string Path { get; set; } = "";
    /// <summary>Case-folded on Windows so C:\Media and c:\media are one root.</summary>
    public string PathKey { get; set; } = "";
    public string? Label { get; set; }
    public bool Enabled { get; set; } = true;
    public LibraryRootState LastState { get; set; } = LibraryRootState.Unknown;
    public string? LastMessage { get; set; }
    public DateTimeOffset? LastCheckedUtc { get; set; }
    /// <summary>When a complete, non-partial scan of this folder was last applied. Null means never.</summary>
    public DateTimeOffset? LastSuccessfulScanUtc { get; set; }
    /// <summary>True only when the most recent apply read this folder completely. A partial or failed scan sets it false.</summary>
    public bool LastScanComplete { get; set; }
}

/// <summary>Maps a path as Sonarr/Radarr saw it (often a Linux container path) to where the same folder is on this PC.</summary>
public class PathMapping
{
    public int Id { get; set; }
    public MediaType MediaType { get; set; }
    public string SourcePrefix { get; set; } = "";
    public string TargetPrefix { get; set; } = "";
}

/// <summary>A media file OneArr has verified on disk, linked to one movie or to one or more episodes.</summary>
public class MediaFile
{
    public int Id { get; set; }
    public string Path { get; set; } = "";
    /// <summary>Lookup key: the path, case-folded on Windows. Unique, so rescanning never duplicates a file.</summary>
    public string PathKey { get; set; } = "";
    public long SizeBytes { get; set; }
    public MediaFileStatus Status { get; set; } = MediaFileStatus.Present;
    public int? LibraryRootId { get; set; }
    public int? MediaItemId { get; set; }
    public int? Resolution { get; set; }
    /// <summary>Source (bluray, remux, webdl, webrip, hdtv, unknown) and PROPER/REPACK revision, from the release or file name.
    /// Rows written before remux was its own source say "bluray" for remuxes too; SourceRank treats the two as equal.</summary>
    public string? Source { get; set; }
    public int Revision { get; set; } = 1;
    /// <summary>The release this file came from, when OneArr imported it.</summary>
    public string? ReleaseTitle { get; set; }
    public string MatchMethod { get; set; } = "";
    // ffprobe results, filled by media probing (scan/import trigger or the backfill job).
    // All null until probed; ProbedAtUtc is set on success AND failure, with ProbeError
    // carrying the failure, so "unprobed" (ProbedAtUtc null) is distinct from "probe failed"
    // and the backfill never retries a corrupt file forever. Audio/subtitle tracks are JSON
    // arrays (codec/channels/language, codec/language/forced) — read by later features,
    // never queried by column, so they do not get their own tables yet.
    public string? VideoCodec { get; set; }
    public int? VideoWidth { get; set; }
    public int? VideoHeight { get; set; }
    /// <summary>Overall container bitrate in bits per second, as ffprobe reports it.</summary>
    public long? BitrateBps { get; set; }
    public double? DurationSeconds { get; set; }
    /// <summary>Container format name (matroska, mov, …), first name when ffprobe lists several.</summary>
    public string? Container { get; set; }
    public string? AudioTracksJson { get; set; }
    public string? SubtitleTracksJson { get; set; }
    /// <summary>Video color transfer from ffprobe (bt709, smpte2084 for HDR10, arib-std-b67 for
    /// HLG, …). Null until probed, and null on rows probed before this was captured; the
    /// re-encoder treats null as unknown and re-checks with a fresh probe before encoding.</summary>
    public string? ColorTransfer { get; set; }
    public DateTimeOffset? ProbedAtUtc { get; set; }
    public string? ProbeError { get; set; }
    // Sampled-hash cache for exact-duplicate detection (head/middle/tail samples, see
    // DuplicateService). Valid only while size and last-write time still match the values
    // it was computed from; any change invalidates it and the hash is recomputed on demand.
    public string? SampledHash { get; set; }
    public long? SampledHashSizeBytes { get; set; }
    public long? SampledHashMtimeTicks { get; set; }
    public DateTimeOffset FirstSeenUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastVerifiedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<MediaFileEpisode> EpisodeLinks { get; set; } = new();
}

public class MediaFileEpisode
{
    public int MediaFileId { get; set; }
    public MediaFile? MediaFile { get; set; }
    public int EpisodeId { get; set; }
}

/// <summary>A reviewed, read-only scan result. Applying it is a separate, explicit step that revalidates each file.</summary>
public class LibraryScanPlan
{
    public int Id { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? AppliedUtc { get; set; }
    public string PlanJson { get; set; } = "";
}

public enum QuarantineState
{
    /// <summary>The file sits in the quarantine folder and can be moved back (undo).</summary>
    Held = 0,
    /// <summary>The file was moved back to its original path.</summary>
    Restored = 1,
    /// <summary>The file was hard-deleted by the retention purge. The only hard delete in duplicate removal.</summary>
    Purged = 2,
}

/// <summary>
/// One file removed as a duplicate and held in quarantine (the recycle bin folder from Settings).
/// The MediaFile row keeps the original path and status Quarantined; this record carries where the
/// bytes actually are, so undo and the retention purge never have to guess. Sidecar subtitles move
/// with the video and are recorded here so undo restores them too.
/// </summary>
public class QuarantinedFile
{
    public int Id { get; set; }
    public int MediaFileId { get; set; }
    /// <summary>Where the file lived in the library. Undo moves it back here and refuses if occupied.</summary>
    public string OriginalPath { get; set; } = "";
    /// <summary>Where the file sits in quarantine now.</summary>
    public string QuarantinePath { get; set; } = "";
    public long SizeBytes { get; set; }
    /// <summary>JSON array of {original, quarantine} sidecar subtitle paths moved with the video.</summary>
    public string SidecarsJson { get; set; } = "[]";
    /// <summary>Why it was removed, in plain words (duplicate of what, kept file summary).</summary>
    public string Reason { get; set; } = "";
    public QuarantineState State { get; set; } = QuarantineState.Held;
    public DateTimeOffset QuarantinedAtUtc { get; set; }
    public DateTimeOffset? ResolvedAtUtc { get; set; }
}

/// <summary>
/// An operator's "fixed it" for a problem that blocks nothing (a failed import, an unmatched file). The problem stays hidden while
/// its version is unchanged, so a new failure of the same download still shows.
/// </summary>
public class ProblemDismissal
{
    public int Id { get; set; }
    /// <summary>Problem kind and record id, for example "import-failed:42".</summary>
    public string Key { get; set; } = "";
    /// <summary>What the problem looked like when dismissed. A different value brings the problem back.</summary>
    public string Version { get; set; } = "";
    public DateTimeOffset DismissedUtc { get; set; }
}

public enum ReencodeJobStatus
{
    Queued = 0,
    Running = 1,
    /// <summary>Paused by the operator. A running encode is stopped and its temp output discarded;
    /// resuming re-queues and encodes from the start (ffmpeg has no safe resume here).</summary>
    Paused = 2,
    Done = 3,
    Failed = 4,
    Cancelled = 5,
    /// <summary>The encode finished and verified, but was not smaller by the required minimum,
    /// so the output was discarded and the original left untouched.</summary>
    DiscardedNotSmaller = 6,
    /// <summary>Deliberately not encoded (e.g. HDR with skip-HDR on). Original untouched.</summary>
    Skipped = 7,
}

/// <summary>
/// One queued re-encode of a library file. The rule values that produced the job are snapshotted
/// onto the row, so editing the rule never changes work already queued. The original file is
/// never deleted by the encode path: on a verified swap it moves to quarantine (a
/// QuarantinedFile row, same mechanism as duplicate removal) and the replacement takes its
/// place by rename. No FK to MediaFile, for the same reason as QuarantinedFile: the job record
/// must survive anything that happens to the library row.
/// </summary>
public class ReencodeJob
{
    public int Id { get; set; }
    public int MediaFileId { get; set; }
    public ReencodeJobStatus Status { get; set; } = ReencodeJobStatus.Queued;
    /// <summary>Library path at enqueue time. Revalidated before encoding and before the swap.</summary>
    public string SourcePath { get; set; } = "";
    public long SourceSizeBytes { get; set; }
    // Rule snapshot.
    public string TargetCodec { get; set; } = "hevc";
    public int Quality { get; set; } = 20;
    /// <summary>Resolved ffmpeg encoder (hevc_nvenc, libx265, …), chosen at enqueue time.</summary>
    public string Encoder { get; set; } = "";
    /// <summary>Optional downscale cap on height (1080, 720, …). 0 keeps the source resolution.</summary>
    public int MaxHeight { get; set; }
    public int MinSavingsPercent { get; set; } = 15;
    public bool SkipHdr { get; set; } = true;
    // Run state.
    public double ProgressPercent { get; set; }
    public long? EtaSeconds { get; set; }
    /// <summary>Temp output beside the source (same volume). Recorded so restart recovery can clean it.</summary>
    public string? TempPath { get; set; }
    /// <summary>Final library path after a successful swap (may differ from SourcePath: tags updated).</summary>
    public string? OutputPath { get; set; }
    public long? OutputSizeBytes { get; set; }
    /// <summary>Where the original went in quarantine after a successful swap.</summary>
    public string? QuarantinePath { get; set; }
    public int Attempts { get; set; }
    /// <summary>Outcome in plain words (why it failed/was discarded/was skipped, or the swap summary).</summary>
    public string? Message { get; set; }
    /// <summary>Tail of ffmpeg's stderr from the last attempt, for diagnosing failures.</summary>
    public string? LogTail { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? FinishedUtc { get; set; }
}
