using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OneArr.Application;
using OneArr.Domain;
using OneArr.Infrastructure.Files;
using OneArr.Infrastructure.Library;
using OneArr.Infrastructure.Persistence;

namespace OneArr.Infrastructure.Services;

// DTOs for the Duplicates page. Property names serialize camelCase like the rest of the API.
public sealed record DuplicateFileDto(
    int MediaFileId, string Path, long SizeBytes, int? Resolution, string? Source, int Revision,
    string? VideoCodec, int? VideoWidth, int? VideoHeight, long? BitrateBps, double? DurationSeconds,
    bool Probed, bool ProbeFailed, string Summary, bool RecommendedKeep,
    bool ExactDuplicate, int? ExactDuplicateOfMediaFileId,
    bool Removable, string? BlockedReason, IReadOnlyList<int> EpisodeIds, bool CoversMultipleEpisodes);

public sealed record DuplicateSetDto(
    string Key, string Kind, int MediaItemId, string Title, int? Year,
    int? EpisodeId, int? SeasonNumber, int? EpisodeNumber, string? EpisodeTitle,
    IReadOnlyList<DuplicateFileDto> Files, long ReclaimableBytes, bool HasExactDuplicates);

public sealed record QuarantineInfoDto(string? Folder, int RetentionDays, string? Problem, int HeldCount, long HeldBytes);

public sealed record SeedingCheckDto(int ClientsChecked, IReadOnlyList<string> UnreachableClients, IReadOnlyList<string> Warnings);

public sealed record DuplicatesPreviewDto(
    IReadOnlyList<DuplicateSetDto> Sets, long TotalReclaimableBytes, int SetCount,
    QuarantineInfoDto Quarantine, SeedingCheckDto Seeding);

public sealed record RemovalRequest(int MediaFileId, string Path, long SizeBytes);

public sealed record RemovalResultDto(int MediaFileId, string Path, bool Moved, string? QuarantinePath, string Message);

public sealed record DuplicateApplyResultDto(
    IReadOnlyList<RemovalResultDto> Results, int MovedCount, int SkippedCount, long ReclaimedBytes);

public sealed record QuarantineEntryDto(
    int Id, int MediaFileId, string OriginalPath, string QuarantinePath, long SizeBytes,
    string Reason, DateTimeOffset QuarantinedAtUtc, DateTimeOffset? PurgeAfterUtc, bool FilePresent);

public sealed record QuarantineListDto(
    string? Folder, int RetentionDays, IReadOnlyList<QuarantineEntryDto> Entries, long TotalBytes);

public sealed record QuarantinePurgeResultDto(int PurgedCount, long PurgedBytes, int RetentionDays, string Message);

/// <summary>
/// Duplicate finder and quarantine. Present files are grouped by movie and by episode; a group
/// with more than one file is a duplicate set. Removal is preview -&gt; explicit confirm -&gt; apply
/// with full revalidation, and the only destination is quarantine: the recycle bin folder from
/// Settings, reused as-is (same-drive rename only, exactly like upgrade recycling — a quarantine
/// on another drive is refused with a clear message, never copied-and-deleted). Nothing is hard
/// deleted here except the retention purge of quarantine contents past their retention window.
///
/// Safety rules, all enforced again at apply time (the preview is never trusted):
/// - The last present copy of a movie or episode is never removed. A multi-episode file is
///   removable only when every episode it covers keeps another present file outside the batch.
/// - A file still in a download client (seeding, paused-complete, or downloading) is never
///   touched. When seeding state cannot be determined for a file under a download path, it is
///   treated as seeding (fail closed).
/// - Path and size must match the preview exactly; changed files are skipped and reported.
/// </summary>
public sealed class DuplicateService
{
    public const int DefaultRetentionDays = 30;
    public const int MaxRetentionDays = 3650;

    private static readonly JsonSerializerOptions SidecarJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IDbContextFactory<OneArrDbContext> _db;
    private readonly SettingsStore _settings;
    private readonly SeedingCheck _seeding;
    private readonly TimeProvider _time;
    private readonly ILogger<DuplicateService> _log;

    public DuplicateService(IDbContextFactory<OneArrDbContext> db, SettingsStore settings,
        IDownloadClient client, TimeProvider time, ILogger<DuplicateService> log)
    {
        _db = db;
        _settings = settings;
        _seeding = new SeedingCheck(db, settings, client, log);
        _time = time;
        _log = log;
    }

    // ---------- preview ----------

    public async Task<DuplicatesPreviewDto> GetPreviewAsync(CancellationToken ct = default)
    {
        var state = await LoadStateAsync(ct);
        var seeding = await CheckSeedingAsync(state, ct);
        await MarkExactDuplicatesAsync(state, ct);

        var sets = new List<DuplicateSetDto>();
        foreach (var group in state.Groups.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(g => g.SeasonNumber ?? 0).ThenBy(g => g.EpisodeNumber ?? 0))
        {
            var ranked = group.Files.OrderBy(f => f, Comparer<FileFacts>.Create(CompareKeep)).ToList();
            var keep = ranked[0];
            var files = ranked.Select(f => ToDto(f, keep, state, seeding)).ToList();
            // Reclaimable assumes the recommended keep stays and every removable other file goes.
            // A file shared by several episode sets is counted in each set it appears in, so the
            // per-set numbers can overlap; the total below deduplicates by file.
            var reclaimable = ranked.Skip(1).Where(f => BlockedReason(f, state, seeding, plannedRemoved: null) is null)
                .Sum(f => f.Row.SizeBytes);
            sets.Add(new DuplicateSetDto(
                group.Key, group.Kind, group.MediaItemId, group.Title, group.Year,
                group.EpisodeId, group.SeasonNumber, group.EpisodeNumber, group.EpisodeTitle,
                files, reclaimable, ranked.Any(f => f.ExactDuplicateOf is not null)));
        }

        var totalReclaimable = state.Files
            .Where(f => f.InDuplicateSet && !f.IsRecommendedKeepSomewhere
                        && BlockedReason(f, state, seeding, plannedRemoved: null) is null)
            .Sum(f => f.Row.SizeBytes);

        return new DuplicatesPreviewDto(sets, totalReclaimable, sets.Count,
            await QuarantineInfoAsync(state, ct), seeding.Report);
    }

    private DuplicateFileDto ToDto(FileFacts f, FileFacts keep, State state, SeedingVerdicts seeding)
    {
        var blocked = BlockedReason(f, state, seeding, plannedRemoved: null);
        return new DuplicateFileDto(
            f.Row.Id, f.Row.Path, f.Row.SizeBytes, f.Row.Resolution, f.Row.Source, f.Row.Revision,
            f.Row.VideoCodec, f.Row.VideoWidth, f.Row.VideoHeight, f.Row.BitrateBps, f.Row.DurationSeconds,
            Probed: f.Row.ProbedAtUtc is not null && f.Row.ProbeError is null,
            ProbeFailed: f.Row.ProbeError is not null,
            Summary: Summarize(f.Row),
            RecommendedKeep: ReferenceEquals(f, keep),
            ExactDuplicate: f.ExactDuplicateOf is not null,
            ExactDuplicateOfMediaFileId: f.ExactDuplicateOf,
            Removable: blocked is null,
            BlockedReason: blocked,
            EpisodeIds: f.EpisodeIds,
            CoversMultipleEpisodes: f.EpisodeIds.Count > 1);
    }

    /// <summary>Why this file cannot be removed right now, or null when it can. Used identically by
    /// preview and apply; at apply, <paramref name="plannedRemoved"/> holds files already moved in
    /// this batch so last-copy checks see the batch as a whole.</summary>
    private string? BlockedReason(FileFacts f, State state, SeedingVerdicts seeding, HashSet<int>? plannedRemoved)
    {
        if (seeding.Blocked.TryGetValue(f.Row.Id, out var seedingReason)) return seedingReason;

        bool Survives(FileFacts other) =>
            other.Row.Id != f.Row.Id && (plannedRemoved is null || !plannedRemoved.Contains(other.Row.Id));

        if (f.Row.MediaItemId is int movieId && state.Items.TryGetValue(movieId, out var item)
            && item.MediaType == MediaType.Movie)
        {
            if (!state.Files.Any(o => o.Row.MediaItemId == movieId && Survives(o)))
                return "Last present copy of this movie — never removed";
        }
        foreach (var episodeId in f.EpisodeIds)
        {
            if (!state.Files.Any(o => o.EpisodeIds.Contains(episodeId) && Survives(o)))
            {
                var label = state.Episodes.TryGetValue(episodeId, out var ep)
                    ? $"S{ep.SeasonNumber:00}E{ep.EpisodeNumber:00}" : "an episode it covers";
                return f.EpisodeIds.Count > 1
                    ? $"Covers {f.EpisodeIds.Count} episodes and is the last present copy of {label} — never removed"
                    : $"Last present copy of {label} — never removed";
            }
        }
        if (f.Row.MediaItemId is null && f.EpisodeIds.Count == 0)
            return "Not linked to a movie or episode, so it is not a duplicate of anything";
        if (RecycleBin.Problem(state.RecycleBin, f.Row.Path) is string problem)
            return problem + ". Duplicates are quarantined there, never deleted";
        return null;
    }

    // ---------- apply ----------

    public async Task<DuplicateApplyResultDto> ApplyAsync(IReadOnlyList<RemovalRequest> removals, CancellationToken ct = default)
    {
        if (removals.Count == 0) throw new ArgumentException("No files were selected for removal");
        if (removals.Select(r => r.MediaFileId).Distinct().Count() != removals.Count)
            throw new ArgumentException("The same file was selected twice");

        var state = await LoadStateAsync(ct);
        var seeding = await CheckSeedingAsync(state, ct);
        var plannedRemoved = new HashSet<int>();
        var results = new List<RemovalResultDto>();
        long reclaimed = 0;

        foreach (var request in removals)
        {
            var result = await ApplyOneAsync(request, state, seeding, plannedRemoved, ct);
            results.Add(result);
            if (result.Moved)
            {
                plannedRemoved.Add(request.MediaFileId);
                reclaimed += request.SizeBytes;
            }
        }
        return new DuplicateApplyResultDto(results,
            results.Count(r => r.Moved), results.Count(r => !r.Moved), reclaimed);
    }

    private async Task<RemovalResultDto> ApplyOneAsync(RemovalRequest request, State state,
        SeedingVerdicts seeding, HashSet<int> plannedRemoved, CancellationToken ct)
    {
        RemovalResultDto Skip(string message) => new(request.MediaFileId, request.Path, false, null, message);

        if (!state.FilesById.TryGetValue(request.MediaFileId, out var facts))
            return Skip("Skipped: no longer a present library file (changed since preview)");
        var row = facts.Row;
        if (!string.Equals(row.Path, request.Path, StringComparison.Ordinal))
            return Skip("Skipped: path changed since preview");
        if (row.SizeBytes != request.SizeBytes)
            return Skip("Skipped: size changed since preview");
        var info = new FileInfo(row.Path);
        if (!info.Exists)
            return Skip("Skipped: file is no longer on disk");
        if (info.Length != request.SizeBytes)
            return Skip("Skipped: file size on disk changed since preview");
        if (!facts.InDuplicateSet)
            return Skip("Skipped: no longer a duplicate (the other copy is gone)");
        if (BlockedReason(facts, state, seeding, plannedRemoved) is string blocked)
            return Skip("Skipped: " + blocked);

        var now = _time.GetUtcNow();
        var sidecars = Subtitles.Sidecars(row.Path);
        var movedSidecars = new List<(string Original, string Quarantine)>();
        string movedTo;
        try
        {
            foreach (var sidecar in sidecars)
                movedSidecars.Add((sidecar, RecycleBin.Move(state.RecycleBin!, sidecar, now)));
            movedTo = RecycleBin.Move(state.RecycleBin!, row.Path, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Roll sidecars back so a failed removal leaves the library exactly as it was.
            foreach (var (original, quarantine) in movedSidecars)
            {
                try { if (!File.Exists(original)) File.Move(quarantine, original); }
                catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException)
                {
                    _log.LogWarning("Duplicate removal failed and a sidecar could not be moved back: {Quarantine} (was {Original}): {Message}",
                        quarantine, original, rollbackEx.Message);
                }
            }
            return Skip("Skipped: could not move to quarantine: " + ex.Message);
        }

        await using var db = await _db.CreateDbContextAsync(ct);
        var tracked = await db.MediaFiles.FirstAsync(f => f.Id == row.Id, ct);
        tracked.Status = MediaFileStatus.Quarantined;
        db.QuarantinedFiles.Add(new QuarantinedFile
        {
            MediaFileId = row.Id,
            OriginalPath = row.Path,
            QuarantinePath = movedTo,
            SizeBytes = row.SizeBytes,
            SidecarsJson = JsonSerializer.Serialize(
                movedSidecars.Select(s => new SidecarMove { Original = s.Original, Quarantine = s.Quarantine }), SidecarJson),
            Reason = ReasonFor(facts, state),
            State = QuarantineState.Held,
            QuarantinedAtUtc = now,
        });
        await db.SaveChangesAsync(ct);
        await RecalculateHasFileAsync(db, facts, ct);
        _log.LogInformation("Quarantined duplicate {Path} -> {QuarantinePath} ({SizeBytes} bytes)",
            row.Path, movedTo, row.SizeBytes);
        return new RemovalResultDto(row.Id, row.Path, true, movedTo,
            $"Moved to quarantine ({Summarize(row)}). Undo is available from the quarantine list.");
    }

    private string ReasonFor(FileFacts facts, State state)
    {
        var titles = new List<string>();
        if (facts.Row.MediaItemId is int id && state.Items.TryGetValue(id, out var item))
            titles.Add(item.Year is int y ? $"{item.Title} ({y})" : item.Title);
        foreach (var episodeId in facts.EpisodeIds)
        {
            if (state.Episodes.TryGetValue(episodeId, out var ep)
                && state.Items.TryGetValue(ep.MediaItemId, out var series))
                titles.Add($"{series.Title} S{ep.SeasonNumber:00}E{ep.EpisodeNumber:00}");
        }
        var what = titles.Count > 0 ? string.Join(", ", titles.Distinct()) : "library";
        return $"Duplicate of {what} — removed {Summarize(facts.Row)}";
    }

    // ---------- quarantine list, undo, retention ----------

    public async Task<QuarantineListDto> GetQuarantineAsync(CancellationToken ct = default)
    {
        var folder = await _settings.GetAsync(SettingKeys.RecycleBin, ct);
        var retention = await GetRetentionDaysAsync(ct);
        await using var db = await _db.CreateDbContextAsync(ct);
        var held = (await db.QuarantinedFiles.AsNoTracking()
            .Where(q => q.State == QuarantineState.Held)
            .ToListAsync(ct))
            .OrderByDescending(q => q.QuarantinedAtUtc).ToList();
        var entries = held.Select(q => new QuarantineEntryDto(
            q.Id, q.MediaFileId, q.OriginalPath, q.QuarantinePath, q.SizeBytes, q.Reason,
            q.QuarantinedAtUtc,
            retention > 0 ? q.QuarantinedAtUtc.AddDays(retention) : null,
            File.Exists(q.QuarantinePath))).ToList();
        return new QuarantineListDto(folder, retention, entries, entries.Sum(e => e.SizeBytes));
    }

    /// <summary>Moves a quarantined file (and its sidecars) back to its original path. Refuses when
    /// the destination is occupied — undo never overwrites anything.</summary>
    public async Task<QuarantineEntryDto> UndoAsync(int quarantineId, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var entry = await db.QuarantinedFiles.FirstOrDefaultAsync(q => q.Id == quarantineId, ct)
            ?? throw new ArgumentException("That quarantine entry no longer exists");
        if (entry.State != QuarantineState.Held)
            throw new ArgumentException($"That file was already {entry.State.ToString().ToLowerInvariant()}");
        if (!File.Exists(entry.QuarantinePath))
            throw new ArgumentException($"The quarantined file is missing from disk: {entry.QuarantinePath}");
        if (File.Exists(entry.OriginalPath) || Directory.Exists(entry.OriginalPath))
            throw new ArgumentException($"Cannot undo: something already exists at {entry.OriginalPath}");
        var sidecars = ReadSidecars(entry);
        foreach (var sidecar in sidecars)
        {
            if (File.Exists(sidecar.Quarantine) && File.Exists(sidecar.Original))
                throw new ArgumentException($"Cannot undo: a subtitle already exists at {sidecar.Original}");
        }

        var folder = Path.GetDirectoryName(entry.OriginalPath);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        var movedSidecars = new List<SidecarMove>();
        try
        {
            File.Move(entry.QuarantinePath, entry.OriginalPath, overwrite: false);
            foreach (var sidecar in sidecars.Where(s => File.Exists(s.Quarantine)))
            {
                File.Move(sidecar.Quarantine, sidecar.Original, overwrite: false);
                movedSidecars.Add(sidecar);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort rollback: if the video went back but a sidecar failed, the video stays
            // back (that is the operator's intent) and the failure is reported, not hidden.
            if (File.Exists(entry.OriginalPath) && movedSidecars.Count < sidecars.Count(s => File.Exists(s.Quarantine)))
                _log.LogWarning("Undo of {Path} restored the video but a sidecar failed: {Message}", entry.OriginalPath, ex.Message);
            else
                throw new ArgumentException("Could not move the file back: " + ex.Message);
        }

        entry.State = QuarantineState.Restored;
        entry.ResolvedAtUtc = _time.GetUtcNow();
        var row = await db.MediaFiles.Include(f => f.EpisodeLinks)
            .FirstOrDefaultAsync(f => f.Id == entry.MediaFileId, ct);
        FileFacts? facts = null;
        if (row is not null && string.Equals(row.Path, entry.OriginalPath, StringComparison.Ordinal))
        {
            // The file is verified back at the row's path, whatever status a scan left behind.
            row.Status = MediaFileStatus.Present;
            row.LastVerifiedUtc = _time.GetUtcNow();
            facts = new FileFacts(row, row.EpisodeLinks.Select(l => l.EpisodeId).ToList());
        }
        await db.SaveChangesAsync(ct);
        if (facts is not null) await RecalculateHasFileAsync(db, facts, ct);
        _log.LogInformation("Restored quarantined file {QuarantinePath} -> {OriginalPath}",
            entry.QuarantinePath, entry.OriginalPath);
        var retention = await GetRetentionDaysAsync(ct);
        return new QuarantineEntryDto(entry.Id, entry.MediaFileId, entry.OriginalPath, entry.QuarantinePath,
            entry.SizeBytes, entry.Reason, entry.QuarantinedAtUtc,
            retention > 0 ? entry.QuarantinedAtUtc.AddDays(retention) : null, FilePresent: false);
    }

    public async Task<int> GetRetentionDaysAsync(CancellationToken ct = default)
    {
        var raw = await _settings.GetAsync(SettingKeys.QuarantineRetentionDays, ct);
        return int.TryParse(raw, out var days) && days >= 0 && days <= MaxRetentionDays
            ? days : DefaultRetentionDays;
    }

    public async Task<int> SetRetentionDaysAsync(int days, CancellationToken ct = default)
    {
        if (days < 0 || days > MaxRetentionDays)
            throw new ArgumentException($"Retention must be between 0 (never purge) and {MaxRetentionDays} days");
        await _settings.SetAsync(SettingKeys.QuarantineRetentionDays, days.ToString(), ct);
        return days;
    }

    /// <summary>
    /// Hard-deletes quarantined files held past the retention window. This is the only hard delete
    /// in duplicate removal, and it is fenced: only Held entries, only past retention, and only
    /// when the file still sits inside the configured recycle bin folder (if the folder setting
    /// changed, entries outside it are skipped and logged, never deleted on a guess). Retention
    /// 0 disables the purge entirely. Every purge is logged.
    /// </summary>
    public async Task<QuarantinePurgeResultDto> PurgeExpiredAsync(CancellationToken ct = default)
    {
        var retention = await GetRetentionDaysAsync(ct);
        if (retention == 0)
            return new QuarantinePurgeResultDto(0, 0, retention,
                "Retention is set to never purge, so nothing was deleted.");
        var folder = await _settings.GetAsync(SettingKeys.RecycleBin, ct);
        if (string.IsNullOrWhiteSpace(folder))
            return new QuarantinePurgeResultDto(0, 0, retention,
                "No recycle bin folder is set, so nothing was purged.");
        var cutoff = _time.GetUtcNow().AddDays(-retention);
        var windows = OperatingSystem.IsWindows();
        var folderKey = LibraryPaths.Key(folder, windows);

        await using var db = await _db.CreateDbContextAsync(ct);
        // Date filtering in memory: held counts are small and this avoids depending on
        // SQLite DateTimeOffset comparison translation.
        var expired = (await db.QuarantinedFiles
            .Where(q => q.State == QuarantineState.Held)
            .ToListAsync(ct))
            .Where(q => q.QuarantinedAtUtc <= cutoff)
            .OrderBy(q => q.QuarantinedAtUtc).ToList();
        var purged = 0;
        long purgedBytes = 0;
        foreach (var entry in expired)
        {
            ct.ThrowIfCancellationRequested();
            if (!LibraryPaths.IsWithin(LibraryPaths.Key(entry.QuarantinePath, windows), folderKey, windows))
            {
                _log.LogWarning("Quarantine purge skipped {QuarantinePath}: outside the configured recycle bin {Folder}",
                    entry.QuarantinePath, folder);
                continue;
            }
            try
            {
                if (File.Exists(entry.QuarantinePath)) File.Delete(entry.QuarantinePath);
                foreach (var sidecar in ReadSidecars(entry))
                {
                    if (LibraryPaths.IsWithin(LibraryPaths.Key(sidecar.Quarantine, windows), folderKey, windows)
                        && File.Exists(sidecar.Quarantine))
                        File.Delete(sidecar.Quarantine);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("Quarantine purge could not delete {QuarantinePath}: {Message}",
                    entry.QuarantinePath, ex.Message);
                continue;
            }
            entry.State = QuarantineState.Purged;
            entry.ResolvedAtUtc = _time.GetUtcNow();
            purged++;
            purgedBytes += entry.SizeBytes;
            _log.LogInformation("Purged quarantined file past {RetentionDays}-day retention: {QuarantinePath} (was {OriginalPath}, {SizeBytes} bytes)",
                retention, entry.QuarantinePath, entry.OriginalPath, entry.SizeBytes);
        }
        if (purged > 0) await db.SaveChangesAsync(ct);
        return new QuarantinePurgeResultDto(purged, purgedBytes, retention,
            purged == 0
                ? $"Nothing in quarantine is past the {retention}-day retention yet."
                : $"Purged {purged} quarantined file(s) past the {retention}-day retention.");
    }

    private async Task<QuarantineInfoDto> QuarantineInfoAsync(State state, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var held = await db.QuarantinedFiles.AsNoTracking()
            .Where(q => q.State == QuarantineState.Held)
            .Select(q => q.SizeBytes).ToListAsync(ct);
        string? problem = null;
        if (string.IsNullOrWhiteSpace(state.RecycleBin))
            problem = "No recycle bin folder is set (Settings → Media management). Duplicates are moved there, never deleted, so removal is unavailable until it is set.";
        else if (!Path.IsPathFullyQualified(state.RecycleBin))
            problem = "The recycle bin folder must be a full path.";
        return new QuarantineInfoDto(state.RecycleBin, await GetRetentionDaysAsync(ct), problem,
            held.Count, held.Sum());
    }

    // ---------- state loading and grouping ----------

    private sealed class SidecarMove
    {
        public string Original { get; set; } = "";
        public string Quarantine { get; set; } = "";
    }

    private static IReadOnlyList<SidecarMove> ReadSidecars(QuarantinedFile entry)
    {
        try
        {
            return JsonSerializer.Deserialize<List<SidecarMove>>(entry.SidecarsJson, SidecarJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class FileFacts(MediaFile row, IReadOnlyList<int> episodeIds)
    {
        public MediaFile Row { get; } = row;
        public IReadOnlyList<int> EpisodeIds { get; } = episodeIds;
        public bool InDuplicateSet { get; set; }
        public bool IsRecommendedKeepSomewhere { get; set; }
        public int? ExactDuplicateOf { get; set; }
    }

    private sealed record Group(
        string Key, string Kind, int MediaItemId, string Title, int? Year,
        int? EpisodeId, int? SeasonNumber, int? EpisodeNumber, string? EpisodeTitle,
        List<FileFacts> Files);

    private sealed class State
    {
        public required List<FileFacts> Files { get; init; }
        public required Dictionary<int, FileFacts> FilesById { get; init; }
        public required Dictionary<int, MediaItem> Items { get; init; }
        public required Dictionary<int, Episode> Episodes { get; init; }
        public required List<Group> Groups { get; init; }
        public required string? RecycleBin { get; init; }
    }

    private async Task<State> LoadStateAsync(CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var rows = await db.MediaFiles.AsNoTracking().Include(f => f.EpisodeLinks)
            .Where(f => f.Status == MediaFileStatus.Present)
            .ToListAsync(ct);
        var files = rows.Select(r => new FileFacts(r, r.EpisodeLinks.Select(l => l.EpisodeId).ToList())).ToList();
        var itemIds = rows.Where(r => r.MediaItemId is not null).Select(r => r.MediaItemId!.Value).ToHashSet();
        var episodeIds = files.SelectMany(f => f.EpisodeIds).ToHashSet();
        var episodes = episodeIds.Count == 0
            ? new Dictionary<int, Episode>()
            : await db.Episodes.AsNoTracking().Where(e => episodeIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, ct);
        foreach (var ep in episodes.Values) itemIds.Add(ep.MediaItemId);
        var items = itemIds.Count == 0
            ? new Dictionary<int, MediaItem>()
            : await db.MediaItems.AsNoTracking().Where(m => itemIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, ct);

        var groups = new List<Group>();
        // Movies: group by MediaItemId. A series file's MediaItemId (when set) never forms a
        // movie group; episodes are the unit for series.
        foreach (var byMovie in files.Where(f => f.Row.MediaItemId is int id
                        && items.TryGetValue(id, out var item) && item.MediaType == MediaType.Movie)
                     .GroupBy(f => f.Row.MediaItemId!.Value))
        {
            var list = byMovie.ToList();
            if (list.Count < 2) continue;
            var item = items[byMovie.Key];
            groups.Add(new Group($"movie:{item.Id}", "movie", item.Id, item.Title, item.Year,
                null, null, null, null, list));
        }
        // Episodes: group by episode link. A multi-episode file appears in each of its episodes'
        // sets; removability is judged across all of them (see BlockedReason).
        foreach (var episodeId in episodeIds)
        {
            var list = files.Where(f => f.EpisodeIds.Contains(episodeId)).ToList();
            if (list.Count < 2 || !episodes.TryGetValue(episodeId, out var ep)) continue;
            var series = items.GetValueOrDefault(ep.MediaItemId);
            groups.Add(new Group($"episode:{ep.Id}", "episode", ep.MediaItemId,
                series?.Title ?? "Unknown series", series?.Year,
                ep.Id, ep.SeasonNumber, ep.EpisodeNumber, ep.Title, list));
        }
        foreach (var group in groups)
        {
            var ranked = group.Files.OrderBy(f => f, Comparer<FileFacts>.Create(CompareKeep)).ToList();
            foreach (var f in group.Files) f.InDuplicateSet = true;
            ranked[0].IsRecommendedKeepSomewhere = true;
        }

        return new State
        {
            Files = files,
            FilesById = files.ToDictionary(f => f.Row.Id),
            Items = items,
            Episodes = episodes,
            Groups = groups,
            RecycleBin = await _settings.GetAsync(SettingKeys.RecycleBin, ct),
        };
    }

    // ---------- exact duplicates (sampled hash, on demand, cached) ----------

    /// <summary>Flags exact duplicates inside each set: same size and same sampled hash. Hashes are
    /// computed only for same-size candidates in a set, and cached on the MediaFile row keyed by
    /// size + last-write time, so repeat previews do not re-read the samples.</summary>
    private async Task MarkExactDuplicatesAsync(State state, CancellationToken ct)
    {
        var candidates = state.Groups.SelectMany(g => g.Files).DistinctBy(f => f.Row.Id)
            .GroupBy(f => f.Row.SizeBytes).Where(g => g.Count() > 1).SelectMany(g => g).ToList();
        if (candidates.Count == 0) return;

        var hashes = new Dictionary<int, string>();
        var toCache = new List<(int Id, string Hash, long Size, long MtimeTicks)>();
        foreach (var facts in candidates)
        {
            var row = facts.Row;
            var info = new FileInfo(row.Path);
            if (!info.Exists) continue;
            var mtimeTicks = info.LastWriteTimeUtc.Ticks;
            if (row.SampledHash is { Length: > 0 } cached
                && row.SampledHashSizeBytes == info.Length
                && row.SampledHashMtimeTicks == mtimeTicks)
            {
                hashes[row.Id] = cached;
                continue;
            }
            var hash = SampledHash.Compute(row.Path);
            if (hash is null) continue;
            hashes[row.Id] = hash;
            toCache.Add((row.Id, hash, info.Length, mtimeTicks));
        }
        if (toCache.Count > 0)
        {
            await using var db = await _db.CreateDbContextAsync(ct);
            var ids = toCache.Select(c => c.Id).ToList();
            var tracked = await db.MediaFiles.Where(f => ids.Contains(f.Id)).ToListAsync(ct);
            foreach (var row in tracked)
            {
                var cache = toCache.First(c => c.Id == row.Id);
                row.SampledHash = cache.Hash;
                row.SampledHashSizeBytes = cache.Size;
                row.SampledHashMtimeTicks = cache.MtimeTicks;
            }
            await db.SaveChangesAsync(ct);
        }

        // Exactness is judged within a set: identical bytes serving different titles are not
        // duplicates of each other. The recommended keep is the reference copy when it matches.
        foreach (var group in state.Groups)
        {
            var ranked = group.Files.OrderBy(f => f, Comparer<FileFacts>.Create(CompareKeep)).ToList();
            foreach (var facts in ranked)
            {
                if (!hashes.TryGetValue(facts.Row.Id, out var hash)) continue;
                var twin = ranked.FirstOrDefault(o => o.Row.Id != facts.Row.Id
                    && o.Row.SizeBytes == facts.Row.SizeBytes
                    && hashes.TryGetValue(o.Row.Id, out var other) && other == hash);
                if (twin is not null) facts.ExactDuplicateOf = twin.Row.Id;
            }
        }
    }

    // ---------- seeding ----------

    private sealed record SeedingVerdicts(IReadOnlyDictionary<int, string> Blocked, SeedingCheckDto Report);

    /// <summary>Delegates to the shared <see cref="SeedingCheck"/> (also used by the re-encoder)
    /// so both features judge seeding identically, fail-closed included.</summary>
    private async Task<SeedingVerdicts> CheckSeedingAsync(State state, CancellationToken ct)
    {
        var (blocked, report) = await _seeding.CheckAsync(
            state.Files.Select(f => (f.Row.Id, f.Row.Path)).ToList(), ct);
        return new SeedingVerdicts(blocked, report);
    }

    // ---------- HasFile recalculation (mirrors LibraryReconciler) ----------

    /// <summary>Mirrors the reconciler's rule for the titles a quarantine/undo touched: HasFile on
    /// when a present file is linked, off only when every linked file is decided-not-present,
    /// untouched while an unknown/inaccessible file could still settle it.</summary>
    private static async Task RecalculateHasFileAsync(OneArrDbContext db, FileFacts facts, CancellationToken ct)
    {
        var episodeIds = facts.EpisodeIds.ToList();
        if (episodeIds.Count > 0)
        {
            var episodes = await db.Episodes.Where(e => episodeIds.Contains(e.Id)).ToListAsync(ct);
            var links = await db.MediaFileEpisodes.AsNoTracking().Include(l => l.MediaFile)
                .Where(l => episodeIds.Contains(l.EpisodeId)).ToListAsync(ct);
            foreach (var ep in episodes)
            {
                var statuses = links.Where(l => l.EpisodeId == ep.Id).Select(l => l.MediaFile!.Status).ToList();
                if (statuses.Contains(MediaFileStatus.Present)) ep.HasFile = true;
                else if (!statuses.Any(s => s is MediaFileStatus.Unknown or MediaFileStatus.Inaccessible))
                    ep.HasFile = false;
            }
            await db.SaveChangesAsync(ct);
            var seriesIds = episodes.Select(e => e.MediaItemId).Distinct().ToList();
            foreach (var series in await db.MediaItems.Where(m => seriesIds.Contains(m.Id)).ToListAsync(ct))
                series.HasFile = await db.Episodes.AnyAsync(e => e.MediaItemId == series.Id && e.HasFile, ct);
            await db.SaveChangesAsync(ct);
        }
        if (facts.Row.MediaItemId is int movieId)
        {
            var movie = await db.MediaItems.FirstOrDefaultAsync(
                m => m.Id == movieId && m.MediaType == MediaType.Movie, ct);
            if (movie is not null)
            {
                var statuses = await db.MediaFiles.AsNoTracking()
                    .Where(f => f.MediaItemId == movieId).Select(f => f.Status).ToListAsync(ct);
                if (statuses.Contains(MediaFileStatus.Present)) movie.HasFile = true;
                else if (!statuses.Any(s => s is MediaFileStatus.Unknown or MediaFileStatus.Inaccessible))
                    movie.HasFile = false;
                await db.SaveChangesAsync(ct);
            }
        }
    }

    // ---------- keep-best ranking ----------

    /// <summary>
    /// Deterministic keep-best order (best first): resolution class (probed dimensions preferred,
    /// filename resolution as fallback), source rank (remux ties with BluRay encode, per
    /// ReleaseParser.SourceRank), revision, codec efficiency (av1 &gt; hevc &gt; vp9 &gt; h264 &gt;
    /// older; filename codec tokens count for unprobed files), probed over unprobed, starved
    /// bitrate penalised, then size — smaller wins a remux-vs-encode tie (the efficient encode
    /// is kept and the remux reclaimed), larger wins otherwise as a bitrate proxy. Path is the
    /// final tiebreak so the order never depends on database row order.
    /// </summary>
    public static int CompareKeep(MediaFile a, MediaFile b) =>
        CompareKeep(new FileFacts(a, []), new FileFacts(b, []));

    private static int CompareKeep(FileFacts x, FileFacts y)
    {
        var a = x.Row;
        var b = y.Row;
        var c = ResolutionClass(b).CompareTo(ResolutionClass(a));
        if (c != 0) return c;
        c = ReleaseParser.SourceRank(b.Source).CompareTo(ReleaseParser.SourceRank(a.Source));
        if (c != 0) return c;
        c = b.Revision.CompareTo(a.Revision);
        if (c != 0) return c;
        c = CodecRank(b).CompareTo(CodecRank(a));
        if (c != 0) return c;
        c = (b.ProbedAtUtc is not null && b.ProbeError is null)
            .CompareTo(a.ProbedAtUtc is not null && a.ProbeError is null);
        if (c != 0) return c;
        c = IsStarved(a).CompareTo(IsStarved(b)); // not-starved (false) first
        if (c != 0) return c;
        var remuxTie = (a.Source == ReleaseParser.SourceRemux && b.Source == ReleaseParser.SourceBluRay)
            || (a.Source == ReleaseParser.SourceBluRay && b.Source == ReleaseParser.SourceRemux);
        c = remuxTie ? a.SizeBytes.CompareTo(b.SizeBytes) : b.SizeBytes.CompareTo(a.SizeBytes);
        if (c != 0) return c;
        return string.Compare(a.Path, b.Path, StringComparison.Ordinal);
    }

    /// <summary>Resolution class (2160/1080/720/480/0). Probed dimensions win over the filename:
    /// a file named 2160p that probes as 1080p ranks as 1080p. Cropped encodes bucket by width
    /// too, so 1920x800 is 1080 class, not 720.</summary>
    public static int ResolutionClass(MediaFile f)
    {
        if (f.VideoHeight is int h && h > 0)
        {
            var w = f.VideoWidth ?? 0;
            if (h >= 1600 || w >= 3000) return 2160;
            if (h >= 900 || w >= 1700) return 1080;
            if (h >= 600 || w >= 1100) return 720;
            return 480;
        }
        return f.Resolution ?? 0;
    }

    public static int CodecRank(MediaFile f)
    {
        var codec = f.VideoCodec?.ToLowerInvariant() ?? FilenameCodec(f.Path);
        return codec switch
        {
            "av1" => 5,
            "hevc" or "h265" => 4,
            "vp9" => 3,
            "h264" or "avc" => 2,
            "mpeg4" or "xvid" or "divx" or "mpeg2video" or "vc1" => 1,
            _ => 0,
        };
    }

    private static string? FilenameCodec(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        if (name.Contains("av1")) return "av1";
        if (name.Contains("x265") || name.Contains("h265") || name.Contains("hevc")) return "hevc";
        if (name.Contains("x264") || name.Contains("h264") || name.Contains("avc")) return "h264";
        if (name.Contains("xvid")) return "xvid";
        if (name.Contains("divx")) return "divx";
        return null;
    }

    /// <summary>A probed file whose bitrate is far too low for its resolution (starved encode).
    /// Unprobed files are never judged starved — unknown is not a defect.</summary>
    private static bool IsStarved(MediaFile f)
    {
        if (f.BitrateBps is not long bitrate || bitrate <= 0) return false;
        var height = f.VideoHeight ?? f.Resolution ?? 0;
        if (height <= 0) return false;
        return bitrate < (long)height * height * 2;
    }

    /// <summary>Explainable one-liner, e.g. "2160p hevc · bluray · 8.2 GB" or
    /// "1080p · webdl · 1.4 GB · unprobed".</summary>
    public static string Summarize(MediaFile f)
    {
        var parts = new List<string>();
        var resClass = ResolutionClass(f);
        parts.Add(resClass > 0 ? $"{resClass}p" : "unknown resolution");
        var codec = f.VideoCodec?.ToLowerInvariant() ?? FilenameCodec(f.Path);
        if (codec is not null) parts[0] += " " + codec;
        if (!string.IsNullOrWhiteSpace(f.Source) && f.Source != "unknown") parts.Add(f.Source);
        if (f.Revision > 1) parts.Add($"revision {f.Revision}");
        parts.Add(FormatSize(f.SizeBytes));
        if (f.ProbeError is not null) parts.Add("probe failed");
        else if (f.ProbedAtUtc is null) parts.Add("unprobed");
        return string.Join(" · ", parts);
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:0.0} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:0.0} GB";
    }
}
