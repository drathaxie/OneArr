using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OneArr.Application;
using OneArr.Domain;
using OneArr.Infrastructure.Files;
using OneArr.Infrastructure.Library;
using OneArr.Infrastructure.Media;
using OneArr.Infrastructure.Persistence;
using OneArr.Infrastructure.Providers;

namespace OneArr.Infrastructure.Services;

public sealed record ImportRunSummary(int FilesConsidered, int Imported, int Failed, int DryRun, string Message);

/// <summary>One file in an import preview. PlannedAction is hardlink, copy, skip, defer, or reject.
/// Nothing in a preview moves, links, copies, renames, or deletes anything.</summary>
public sealed record ImportPlanDto(
    string SourcePath,
    string? DestinationPath,
    long SizeBytes,
    long LastWriteUtcTicks,
    string MediaType,
    string PlannedAction,
    string Reason,
    bool DestinationConflict,
    bool SameVolume,
    List<int> MatchedEpisodeIds,
    List<string> MatchedEpisodeLabels,
    bool ReplacesExisting = false);

public sealed record ImportPreviewDto(int PreviewId, int JobId, DateTimeOffset CreatedAt, List<ImportPlanDto> Plans, string Fingerprint);

/// <summary>Thrown when an import apply no longer matches its preview. The endpoint turns this into
/// a 409 carrying a fresh preview, so the user reviews the changed plan instead of applying stale one.</summary>
public sealed class StalePreviewException : Exception
{
    public StalePreviewException(ImportPreviewDto fresh) : base("The import plan changed since the preview; review the fresh preview before applying.") { Fresh = fresh; }
    public ImportPreviewDto Fresh { get; }
}

/// <summary>One confirmed bulk approval: a specific job's specific preview. A preview that was
/// merely generated authorizes nothing; only a pair the operator confirmed does.</summary>
public sealed record BulkApproval(int JobId, int PreviewId);

public sealed record BulkApplyResult(int Applied, int SkippedStale, int Failed, string Message);

/// <summary>
/// Syncs qBittorrent state into job records and imports completed downloads through SafeImporter.
/// Queue identity rule: a job belongs to exactly one client (DownloadClientId, recorded at grab).
/// Only that client's list may update it or mark it missing, and only when that client is reachable.
/// An owned job whose client is disabled or deleted is NEVER matched against other clients: it is
/// left untouched (and surfaced as a client problem) rather than re-associated.
/// Legacy jobs without a client are matched conservatively (hash preferred; name only when unique
/// across all reachable clients) and are marked missing only when no reachable client reports them.
/// An unreachable client is recorded as client health, never as a missing download.
/// </summary>
public sealed class DownloadService
{
    private static readonly TimeSpan MissingGracePeriod = TimeSpan.FromMinutes(15);
    private readonly IDbContextFactory<OneArrDbContext> _db;
    private readonly IDownloadClient _client;
    private readonly IImporter _importer;
    private readonly SettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly TimeSpan _quietPeriod;
    private readonly MediaProbeService? _probe;

    public DownloadService(IDbContextFactory<OneArrDbContext> db, IDownloadClient client, IImporter importer, SettingsStore settings, TimeProvider time, MediaProbeService? probe = null)
    {
        _db = db;
        _client = client;
        _importer = importer;
        _settings = settings;
        _time = time;
        _probe = probe;
        // Preview planning must defer exactly like the real import does. In production the
        // importer uses the 30 s default; tests use a zero period for speed.
        _quietPeriod = (importer as SafeImporter)?.QuietPeriod ?? SafeImporter.DefaultQuietPeriod;
    }

    public async Task<int> SyncQueueAsync(CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var now = _time.GetUtcNow();
        var clients = await db.DownloadClients.AsNoTracking().Where(c => c.Enabled).ToListAsync(ct);
        var clientById = clients.ToDictionary(c => c.Id);

        // One fetch per client, each failure isolated: a down client must not abort the sync for
        // the others, and must not make any job look missing.
        var itemsByClient = new Dictionary<int, List<DownloadClientItem>>();
        var reachable = new HashSet<int>();
        foreach (var client in clients)
        {
            try
            {
                var items = (await _client.ListAsync(client, client.MovieCategory, ct))
                    .Concat(await _client.ListAsync(client, client.TvCategory, ct)).ToList();
                itemsByClient[client.Id] = items;
                reachable.Add(client.Id);
                await UpsertHealthAsync(db, client.Id, now, null, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await UpsertHealthAsync(db, client.Id, null, Truncate(ex.Message, 500), now, ct);
            }
        }

        // Jobs eligible for polling: everything except Imported (terminal) and import-failed jobs
        // (operator-retryable). Download-side Failed jobs keep polling so recovery is possible.
        var active = await db.DownloadJobs
            .Where(j => j.Status != DownloadStatus.Imported && !(j.Status == DownloadStatus.Failed && j.ImportFailed) && !j.Blocklisted)
            .ToListAsync(ct);
        var updated = 0;

        foreach (var job in active)
        {
            // Candidate clients for this job: its owner only, when the owner is known. An owned
            // job whose owner is disabled, deleted, or unreachable is left untouched — it never
            // falls back to searching other clients, so it can never be re-associated.
            if (job.DownloadClientId is int owner)
            {
                if (!clientById.ContainsKey(owner) || !reachable.Contains(owner)) continue;
            }
            var candidateIds = job.DownloadClientId is int owned ? new List<int> { owned } : reachable.ToList();
            var candidateReachable = candidateIds.Where(reachable.Contains).ToList();
            if (candidateReachable.Count == 0) continue; // legacy job, no client reachable: leave untouched

            var candidates = candidateReachable.SelectMany(id => itemsByClient[id]).ToList();
            var match = FindMatch(job, candidates);
            if (match is not null)
            {
                job.Hash ??= match.Hash;
                job.Status = QBittorrentClient.MapState(match.State, match.Progress);
                job.Progress = match.Progress;
                job.ClientState = match.State;
                job.ContentPath = match.ContentPath;
                job.DownloadSpeedBps = match.DownloadSpeedBps;
                job.EtaSeconds = match.EtaSeconds;
                job.LastSeenAt = now;
                job.Error = null;
                if (job.Status == DownloadStatus.Completed && job.CompletedAt is null)
                    job.CompletedAt = now;
                job.UpdatedAt = now;
                updated++;
                continue;
            }

            // Unmatched: missing only after the grace period, and only when a candidate client was
            // reachable and still does not report the job.
            if (job.Status is DownloadStatus.Missing) continue;
            var lastSeen = job.LastSeenAt ?? job.CreatedAt;
            if (now - lastSeen > MissingGracePeriod)
            {
                job.Status = DownloadStatus.Missing;
                job.UpdatedAt = now;
                updated++;
            }
        }

        await db.SaveChangesAsync(ct);
        return updated;
    }

    /// <summary>Hash match wins. Name match only when exactly one candidate shares the name, so two
    /// clients (or two torrents in one client) with the same torrent name can never be confused.</summary>
    private static DownloadClientItem? FindMatch(DownloadJob job, List<DownloadClientItem> candidates)
    {
        if (job.Hash is { Length: > 0 } h)
        {
            var byHash = candidates.FirstOrDefault(i => i.Hash == h);
            if (byHash is not null) return byHash;
            // A hash-keyed job that is not reported under its hash is not the same as an unnamed
            // torrent: never fall back to name matching for it.
            return null;
        }
        if (string.IsNullOrEmpty(job.ReleaseTitle)) return null;
        var named = candidates.Where(i => string.Equals(i.Name, job.ReleaseTitle, StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count == 1 ? named[0] : null;
    }

    private static async Task UpsertHealthAsync(OneArrDbContext db, int clientId, DateTimeOffset? seenAt, string? error, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.DownloadClientHealth.FindAsync([clientId], ct);
        if (row is null)
        {
            db.DownloadClientHealth.Add(new DownloadClientHealth { DownloadClientId = clientId, LastSeenAt = seenAt, LastError = error, UpdatedAt = now });
        }
        else
        {
            row.LastSeenAt = seenAt ?? row.LastSeenAt;
            row.LastError = error;
            row.UpdatedAt = now;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>
    /// A deliberately conservative automatic importer, separate from the manual
    /// ImportCompletedAsync bulk engine. Every write passes through the SAME
    /// stored preview, fingerprint recheck and SafeImporter as manual Apply.
    /// Missing setting, dry-run setting, stale qBit observation and ambiguous
    /// media all fail closed. The torrent source is never moved or removed.
    /// </summary>
    public async Task<ImportRunSummary> AutoImportCompletedAsync(CancellationToken ct)
    {
        if (!await _settings.GetBoolAsync(SettingKeys.AutomaticImport, false, ct) ||
            await _settings.GetBoolAsync(SettingKeys.DryRunImport, true, ct))
            return new ImportRunSummary(0, 0, 0, 0, "Automatic import is disabled or dry-run mode is enabled");

        var now = _time.GetUtcNow();
        await using var db = await _db.CreateDbContextAsync(ct);
        // Bounded pass: no unbounded database or filesystem loop on startup.
        var eligibleQueue = db.DownloadJobs.AsNoTracking().Where(j => j.Status == DownloadStatus.Completed);
        var pendingCount = await eligibleQueue.CountAsync(ct);
        // Rotate through bounded pages so old ambiguous jobs cannot starve
        // newer completed jobs forever. At most 20 candidates and 5 planned
        // jobs are inspected in one five-minute scheduler pass.
        const int pageSize = 20;
        var pages = Math.Max(1, (pendingCount + pageSize - 1) / pageSize);
        var page = (int)((now.ToUnixTimeSeconds() / 300) % pages);
        var pending = await eligibleQueue
            .OrderBy(j => j.Id)
            .Skip(page * pageSize)
            .Take(pageSize)
            .Select(j => j.Id)
            .ToListAsync(ct);
        // "considered" counts jobs inspected (bounded by the page). "attempted" counts jobs the pass actually tries to import.
        // Only attempts are budgeted, so held jobs at the front of a page cannot hide importable jobs behind them.
        int considered = 0, attempted = 0, imported = 0, deferred = 0, failed = 0;
        foreach (var id in pending)
        {
            ct.ThrowIfCancellationRequested();
            // Recheck immediately prior to each job; toggling OFF never starts
            // another import on the next job.
            if (!await _settings.GetBoolAsync(SettingKeys.AutomaticImport, false, ct) ||
                await _settings.GetBoolAsync(SettingKeys.DryRunImport, true, ct)) break;
            try
            {
                // Plan/inspect through the same code as the manual preview,
                // but do not generate a stored preview for ineligible jobs.
                await using var planDb = await _db.CreateDbContextAsync(ct);
                var (job, plans) = await PlanJobAsync(planDb, id, ct);
                var media = await planDb.MediaItems.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.Id == job.MediaItemId, ct);
                var owner = job.DownloadClientId is int ownerId
                    ? await planDb.DownloadClients.AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == ownerId, ct)
                    : null;
                // Queue synchronization ran before this pass. A client that
                // just became unreachable is NOT trusted even when its job
                // has a recently cached completed state.
                var health = job.DownloadClientId is int healthId
                    ? await planDb.DownloadClientHealth.AsNoTracking()
                        .FirstOrDefaultAsync(h => h.DownloadClientId == healthId, ct)
                    : null;
                Episode? target = job.EpisodeId is int epId
                    ? await planDb.Episodes.AsNoTracking().FirstOrDefaultAsync(e => e.Id == epId, ct)
                    : null;
                considered++;
                var why = health is null || health.LastError is not null ||
                        health.LastSeenAt is null || now - health.LastSeenAt > TimeSpan.FromMinutes(3)
                    ? "Download client is unreachable or has not reported a recent healthy state"
                    : job.LastSeenAt is null ||
                      Math.Abs((health.LastSeenAt.Value - job.LastSeenAt.Value).TotalSeconds) > 5
                        ? "This torrent was not confirmed in the download client's latest queue poll"
                        : AutoImportReviewReason(job, media, owner, plans, now, target);
                if (why is not null)
                {
                    await RecordHoldAsync(id, why, now, ct);
                    deferred++;
                    continue;
                }

                // Store exactly the verified plans. Apply recomputes and
                // rechecks the fingerprint; a changed source fails closed.
                var preview = new ImportPreview
                {
                    DownloadJobId = id,
                    PlansJson = JsonSerializer.Serialize(plans),
                    Fingerprint = Fingerprint(plans),
                    CreatedAt = _time.GetUtcNow(),
                };
                planDb.ImportPreviews.Add(preview);
                await planDb.SaveChangesAsync(ct);
                if (!await _settings.GetBoolAsync(SettingKeys.AutomaticImport, false, ct) ||
                    await _settings.GetBoolAsync(SettingKeys.DryRunImport, true, ct)) break;

                attempted++;
                await ApplyPreviewAsync(id, preview.Id, ct);
                await using var resultDb = await _db.CreateDbContextAsync(ct);
                var result = await resultDb.DownloadJobs.AsNoTracking().FirstAsync(j => j.Id == id, ct);
                if (result.Status != DownloadStatus.Completed) await RecordHoldAsync(id, null, now, ct);
                if (result.Status == DownloadStatus.Imported) imported++;
                else if (result.Status == DownloadStatus.Failed) failed++;
                else deferred++;
                if (attempted >= 5) break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or IOException
                or InvalidOperationException or StalePreviewException)
            {
                // Never use the destructive older bulk engine as a fallback.
                // The job remains Completed for explicit review/retry, and the reason is shown on it.
                await RecordHoldAsync(id, ex.Message, now, ct);
                deferred++;
            }
        }
        return new ImportRunSummary(considered, imported, failed, deferred,
            $"Auto import: {imported} completed job(s) imported, {deferred} requiring review or retry, {failed} failed");
    }

    /// <summary>Pure fail-closed eligibility for fully completed, recently
    /// observed, unequivocally mapped media. Anything needing judgment is
    /// left for the existing manual preview/apply UI.</summary>
    /// <summary>
    /// Stores why automatic import held a job (null clears it), so the queue can show the reason instead of a bare
    /// "Ready to import". Only these two columns change; nothing about the download or its files does.
    /// </summary>
    private async Task RecordHoldAsync(int jobId, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        var text = reason is { Length: > 500 } ? reason[..500] : reason;
        await using var db = await _db.CreateDbContextAsync(ct);
        await db.DownloadJobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.ImportHoldReason, text)
            .SetProperty(j => j.ImportCheckedAt, now), ct);
    }

    internal static string? AutoImportReviewReason(
        DownloadJob job, MediaItem? media, DownloadClientConfig? owner,
        IReadOnlyList<ImportPlanDto> plans, DateTimeOffset now, Episode? episode)
    {
        if (job.Status != DownloadStatus.Completed || job.Progress < 0.999)
            return "Download is not completely finished";
        // qBittorrent can report 100% while still hashing/checking. Only
        // confirmed upload/seeding or stopped upload states are considered.
        if (job.ClientState is not ("uploading" or "stalledUP" or "queuedUP" or "forcedUP"
            or "pausedUP" or "stoppedUP"))
            return "qBittorrent has not confirmed a stable completed/upload state";
        if (job.DownloadClientId is null || owner is null || !owner.Enabled ||
            string.IsNullOrWhiteSpace(job.Hash))
            return "Download client identity is not verified";
        var category = job.MediaType == MediaType.Movie ? owner.MovieCategory : owner.TvCategory;
        if (string.IsNullOrWhiteSpace(category) || !string.Equals(job.Category, category, StringComparison.OrdinalIgnoreCase))
            return "Download category does not match the owning client";
        if (job.CompletedAt is null || now - job.CompletedAt < TimeSpan.FromMinutes(1) ||
            now - job.CompletedAt > TimeSpan.FromDays(90))
            return "Completion has not been observed or is too old";
        if (job.LastSeenAt is null || now - job.LastSeenAt < TimeSpan.Zero ||
            now - job.LastSeenAt > TimeSpan.FromMinutes(3))
            return "Download client has not confirmed a recent completed state";
        if (media is null || media.Id != job.MediaItemId || media.MediaType != job.MediaType)
            return "Media identity is not verified";
        if (plans.Count == 0 || plans.Count > 32 ||
            plans.Any(p => p.PlannedAction is not ("hardlink" or "copy" or "skip") ||
                p.DestinationConflict || string.IsNullOrWhiteSpace(p.DestinationPath) ||
                p.SizeBytes <= 0))
            return "Files require a manual review or have an unsafe plan";

        var release = new ReleaseParser().Parse(job.ReleaseTitle);
        var releaseKey = ReleaseParser.NormalizeTitle(release.Title);
        if (!media.AlternateTitleList().Prepend(media.Title).Any(t => string.Equals(releaseKey, ReleaseParser.NormalizeTitle(t), StringComparison.Ordinal)))
            return "Release title does not match the media item";
        if (media.MediaType == MediaType.Movie)
        {
            if (media.HasFile || plans.Count != 1 || job.EpisodeId is not null)
                return "Existing movie file, ambiguous movie, or multiple video files";
            if (release.Year is int year && media.Year is int wantedYear && Math.Abs(year - wantedYear) > 1)
                return "Movie year does not match";
            var videoName = new ReleaseParser().Parse(Path.GetFileNameWithoutExtension(plans[0].SourcePath));
            if (!string.Equals(ReleaseParser.NormalizeTitle(videoName.Title),
                ReleaseParser.NormalizeTitle(media.Title), StringComparison.Ordinal))
                return "Movie filename does not match the media item";
            if (videoName.Year is int fileYear && media.Year is int mediaYear &&
                Math.Abs(fileYear - mediaYear) > 1)
                return "Video filename has the wrong movie year";
            return null;
        }

        if (plans.Any(p => p.MatchedEpisodeIds.Count != 1))
            return "Multi-episode or unmatched files require manual review";
        var ids = plans.Select(p => p.MatchedEpisodeIds[0]).ToList();
        if (ids.Distinct().Count() != ids.Count)
            return "Multiple files claim the same episode";
        if (job.EpisodeId is int id && (episode is null || episode.MediaItemId != media.Id ||
            episode.HasFile || plans.Count != 1 || ids[0] != id))
            return "Episode association is ambiguous or already has a file";
        if (job.EpisodeId is null && release.Season is null)
            return "Season-pack title has no reliable season number";
        if (episode is not null && (release.Season is int wantedSeason && wantedSeason != episode.SeasonNumber ||
            release.Episodes.Count > 0 && !release.Episodes.Contains(episode.EpisodeNumber)))
            return "Release title disagrees with the requested episode";
        // A single-episode download may carry an unrelated video in its
        // directory. Do not trust job.EpisodeId without parsing the filename.
        foreach (var plan in plans)
        {
            var matched = LibraryMatcher.ParseEpisodes(Path.GetFileName(plan.SourcePath));
            if (matched.Count != 1) return "Episode filename is ambiguous";
            var videoName = new ReleaseParser().Parse(Path.GetFileNameWithoutExtension(plan.SourcePath));
            if (!string.Equals(ReleaseParser.NormalizeTitle(videoName.Title),
                ReleaseParser.NormalizeTitle(media.Title), StringComparison.Ordinal))
                return "Episode filename belongs to a different series";
            if (job.EpisodeId is int episodeId)
            {
                if (episode is null || matched[0].Season != episode.SeasonNumber ||
                    matched[0].Number != episode.EpisodeNumber)
                    return "Video filename does not match the grabbed episode";
            }
            else if (release.Season is int releaseSeason && matched[0].Season != releaseSeason)
                return "Video season disagrees with the release";
        }
        return null;
    }

    // ---- Import ----

    /// <summary>Bulk import engine. A dry run is strictly read-only: it plans and reports problems
    /// without changing any job, record, or file. Production bulk import (POST /api/import with
    /// dryRun=false) does NOT call this with dryRun=false; it applies only explicitly confirmed
    /// (job, preview) pairs via ApplySelectedAsync, so no production route imports a job on the
    /// strength of a preview that was merely generated.
    /// Completed jobs with a null content path are deliberately included: they must fail visibly
    /// (or report in a dry run), never be silently skipped by the query.</summary>
    public async Task<ImportRunSummary> ImportCompletedAsync(bool dryRun, CancellationToken ct)
    {
        var mediaRoot = await _settings.GetAsync(SettingKeys.MediaRoot, ct);
        var torrentRoot = await _settings.GetAsync(SettingKeys.TorrentRoot, ct);
        if (string.IsNullOrWhiteSpace(mediaRoot) || string.IsNullOrWhiteSpace(torrentRoot))
            return new ImportRunSummary(0, 0, 0, 0, "Set the media root and torrent root paths in Settings before importing");

        await using var db = await _db.CreateDbContextAsync(ct);
        var jobs = await db.DownloadJobs.Where(j => j.Status == DownloadStatus.Completed).ToListAsync(ct);
        var total = new ImportRunSummary(0, 0, 0, 0, "");
        var probeKeys = new List<string>();
        foreach (var job in jobs)
        {
            var one = await ImportJobAsync(db, job, dryRun, mediaRoot, torrentRoot, probeKeys, ct);
            total = new ImportRunSummary(total.FilesConsidered + one.FilesConsidered, total.Imported + one.Imported, total.Failed + one.Failed, total.DryRun + one.DryRun, "");
            await db.SaveChangesAsync(ct);
            // Probing queues only after the import is saved, in the background; it can never
            // fail or block importing, and failures are recorded on the file rows.
            _probe?.QueueProbeKeys(probeKeys);
            probeKeys.Clear();
        }
        var msg = dryRun ? $"Dry run: {total.DryRun} file(s) planned, {total.Failed} problem(s)" : $"Imported {total.Imported} file(s), {total.Failed} failed";
        return total with { Message = msg };
    }

    /// <summary>Imports one Completed job (bulk import engine). Every file outcome is recorded,
    /// even when the importer itself throws, so a failure can never silently abort the run or
    /// lose the error. A dry run writes nothing at all: no job change, no record, no file.</summary>
    private async Task<ImportRunSummary> ImportJobAsync(OneArrDbContext db, DownloadJob job, bool dryRun, string mediaRoot, string torrentRoot, List<string> probeKeys, CancellationToken ct)
    {
        if (job.Status != DownloadStatus.Completed)
            return new ImportRunSummary(0, 0, 1, 0, "Only completed downloads can be imported");
        var media = await db.MediaItems.AsNoTracking().FirstOrDefaultAsync(m => m.Id == job.MediaItemId, ct);
        if (media is null) return await FailJobOrReportAsync(db, job, "The media item for this download no longer exists", dryRun, ct);
        if (string.IsNullOrWhiteSpace(job.ContentPath)) return await FailJobOrReportAsync(db, job, "This download has no content path recorded", dryRun, ct);

        string destRoot;
        try
        {
            destRoot = SafeImporter.CanonicalUnder(mediaRoot, media.RootFolder);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return await FailJobOrReportAsync(db, job, "Root folder is outside the configured media root", dryRun, ct);
        }

        var relFolder = RelativeFolder(media, job, db);
        List<string> files;
        ContentListing? listing = null;
        try
        {
            var contentPath = await ResolveContentPathAsync(job, torrentRoot, ct);
            RequireVisibleContent(contentPath, torrentRoot);
            listing = DescribeContent(contentPath, torrentRoot);
            files = listing.Importable;
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or IOException)
        {
            return await FailJobOrReportAsync(db, job, "Download path mapping: " + ex.Message, dryRun, ct);
        }
        if (files.Count == 0) return await FailJobOrReportAsync(db, job, listing?.Explain() ?? "No importable media files in the completed download", dryRun, ct);

        int considered = 0, imported = 0, failed = 0, planned = 0;
        var jobFailed = false;
        var jobDeferred = false;
        var matchedEpisodeIds = new HashSet<int>();
        var importedFiles = new List<(string Dest, List<int> Episodes)>();
        var unmatched = new List<string>();

        foreach (var file in files)
        {
            considered++;
            ImportOutcome outcome;
            try
            {
                outcome = await _importer.ImportAsync(new ImportRequest(file, destRoot, relFolder, torrentRoot, dryRun, job.Id), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A locked file, an offline drive, or a copy failure must not kill the run or lose
                // the error: it becomes a Failed record for this file and the job is Failed.
                outcome = new ImportOutcome(ImportAction.Failed, "", false, ex.GetType().Name + ": " + Truncate(ex.Message, 500));
            }

            // Dry runs record nothing: the summary counts are the whole report.
            if (!dryRun)
            {
                db.ImportRecords.Add(new ImportRecord
                {
                    DownloadJobId = job.Id,
                    SourcePath = file,
                    DestinationPath = outcome.DestinationPath,
                    Action = outcome.Action,
                    Success = outcome.Success,
                    Message = outcome.Message,
                    CreatedAt = _time.GetUtcNow(),
                });
            }

            if (outcome.Action == ImportAction.Deferred) { jobDeferred = true; continue; }
            if (!outcome.Success) { jobFailed = true; failed++; continue; }
            if (outcome.Action == ImportAction.DryRun) { planned++; continue; }
            if (outcome.Action is ImportAction.Hardlink or ImportAction.Copy or ImportAction.Skipped)
            {
                imported++;
                var matched = MatchedEpisodes(db, media, job, file);
                foreach (var ep in matched) matchedEpisodeIds.Add(ep);
                importedFiles.Add((outcome.DestinationPath, matched));
                if (!dryRun) await ImportSubtitlesAsync(db, job, file, outcome.DestinationPath, files.Count == 1, destRoot, relFolder, torrentRoot, ct);
                // A series pack file that matched no episode is imported but stays unresolved:
                // it gets an Unmatched record and the job is never marked fully Imported.
                if (!dryRun && media.MediaType == MediaType.Series && job.EpisodeId is null && matched.Count == 0)
                {
                    unmatched.Add(file);
                    await AddUnmatchedRecordAsync(db, job.Id, file, outcome.DestinationPath, ct);
                }
            }
        }

        if (!dryRun && !jobDeferred)
        {
            var tracked = await db.DownloadJobs.FirstAsync(j => j.Id == job.Id, ct);
            tracked.UpdatedAt = _time.GetUtcNow();
            if (jobFailed)
            {
                tracked.Status = DownloadStatus.Failed;
                tracked.ImportFailed = true;
                tracked.Error = "One or more files failed to import; see import records";
            }
            else
            {
                await RecycleReplacedFilesAsync(db, media, job, importedFiles, ct);
                await MarkHaveFileAsync(db, job, media, matchedEpisodeIds, ct);
                await LinkImportedFilesAsync(db, media, importedFiles, ct, job.ReleaseTitle, probeKeys);
                if (unmatched.Count > 0)
                {
                    tracked.Status = DownloadStatus.Completed;
                    tracked.ImportFailed = false;
                    tracked.Error = $"{unmatched.Count} file(s) imported but unmatched to any episode; see import records";
                }
                else
                {
                    tracked.Status = DownloadStatus.Imported;
                    tracked.ImportFailed = false;
                    tracked.Error = null;
                }
            }
        }
        return new ImportRunSummary(considered, imported, failed, planned, "");
    }

    /// <summary>Real runs fail the job persistently; dry runs only report the problem.</summary>
    private async Task<ImportRunSummary> FailJobOrReportAsync(OneArrDbContext db, DownloadJob job, string error, bool dryRun, CancellationToken ct) =>
        dryRun ? new ImportRunSummary(0, 0, 1, 0, error) : await FailJobAsync(db, job, error, ct);

    /// <summary>Records an unmatched import once per (job, source). The file is in the library;
    /// the record is what keeps that fact visible instead of silently marking the job Imported.</summary>
    private async Task AddUnmatchedRecordAsync(OneArrDbContext db, int jobId, string source, string dest, CancellationToken ct)
    {
        var exists = await db.ImportRecords.AnyAsync(r => r.DownloadJobId == jobId && r.SourcePath == source && r.Action == ImportAction.Unmatched, ct);
        if (exists) return;
        db.ImportRecords.Add(new ImportRecord
        {
            DownloadJobId = jobId,
            SourcePath = source,
            DestinationPath = dest,
            Action = ImportAction.Unmatched,
            Success = false,
            Message = "Imported but unmatched to any episode; no episode was marked available",
            CreatedAt = _time.GetUtcNow(),
        });
    }

    /// <summary>Creates the MediaFile / MediaFileEpisode rows the Details → Files view reads, so
    /// availability is backed by verified file associations instead of bare HasFile flags. Rows
    /// are keyed by PathKey (the same key the library reconciler uses), so a rescan or a
    /// re-import reuses the row instead of duplicating it, and episode links are unioned.</summary>
    private async Task LinkImportedFilesAsync(OneArrDbContext db, MediaItem media, List<(string Dest, List<int> Episodes)> files, CancellationToken ct, string? releaseTitle = null, List<string>? probeKeys = null)
    {
        var now = _time.GetUtcNow();
        // Quality comes from the release name: a renamed file may no longer carry it.
        var quality = new ReleaseParser().Parse(string.IsNullOrWhiteSpace(releaseTitle) ? "" : releaseTitle);
        var windows = OperatingSystem.IsWindows();
        foreach (var (dest, episodeIds) in files)
        {
            if (string.IsNullOrWhiteSpace(dest)) continue;
            var key = LibraryPaths.Key(dest, windows);
            var row = await db.MediaFiles.FirstOrDefaultAsync(f => f.PathKey == key, ct);
            long size = 0;
            try { if (File.Exists(dest)) size = new FileInfo(dest).Length; } catch { /* size stays unknown */ }
            var fileQuality = releaseTitle is null ? new ReleaseParser().Parse(Path.GetFileName(dest)) : quality;
            if (row is null)
            {
                row = new MediaFile { Path = dest, PathKey = key, SizeBytes = size, Status = MediaFileStatus.Present, MediaItemId = media.Id, MatchMethod = "import", FirstSeenUtc = now, LastVerifiedUtc = now };
                row.Resolution = fileQuality.Resolution ?? LibraryMatcher.ParseResolution(dest);
                row.Source = fileQuality.Source;
                row.Revision = fileQuality.Revision;
                row.ReleaseTitle = releaseTitle;
                db.MediaFiles.Add(row);
                foreach (var ep in episodeIds) row.EpisodeLinks.Add(new MediaFileEpisode { EpisodeId = ep });
            }
            else
            {
                row.Path = dest;
                // A replaced file (same path, new size) must not keep the old file's probe data.
                MediaProbeService.ClearIfSizeChanged(row, size);
                row.SizeBytes = size;
                row.Status = MediaFileStatus.Present;
                row.MediaItemId = media.Id;
                row.MatchMethod = "import";
                row.LastVerifiedUtc = now;
                row.Resolution = fileQuality.Resolution ?? row.Resolution;
                row.Source = fileQuality.Source;
                row.Revision = fileQuality.Revision;
                row.ReleaseTitle = releaseTitle ?? row.ReleaseTitle;
                var have = (await db.MediaFileEpisodes.Where(l => l.MediaFileId == row.Id).Select(l => l.EpisodeId).ToListAsync(ct)).ToHashSet();
                foreach (var ep in episodeIds.Where(e => !have.Contains(e)))
                    db.MediaFileEpisodes.Add(new MediaFileEpisode { MediaFileId = row.Id, EpisodeId = ep });
            }
            if (row.ProbedAtUtc is null) probeKeys?.Add(key);
        }
    }

    /// <summary>
    /// Copies (or hardlinks) the subtitles that belong to an imported video next to it, named after it, through the same safe
    /// importer: inside the roots only, never overwriting, source untouched. A subtitle that cannot be imported is recorded and
    /// skipped; it never fails the video's import.
    /// </summary>
    private async Task ImportSubtitlesAsync(OneArrDbContext db, DownloadJob job, string videoSource, string videoDest, bool onlyVideo,
        string destRoot, string relFolder, string torrentRoot, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(videoDest)) return;
        IReadOnlyList<string> subs;
        try { subs = Subtitles.For(videoSource, onlyVideo); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newBase = Path.GetFileNameWithoutExtension(videoDest);
        var oldBase = Path.GetFileNameWithoutExtension(videoSource);
        foreach (var sub in subs.Take(40))
        {
            var name = Subtitles.DestinationName(newBase, sub, oldBase);
            // Two subtitles with the same language and flags: number the later ones rather than dropping them.
            for (var i = 2; !used.Add(name); i++)
                name = Path.GetFileNameWithoutExtension(Subtitles.DestinationName(newBase, sub, oldBase)) + $".{i}" + Path.GetExtension(sub).ToLowerInvariant();
            ImportOutcome outcome;
            try
            {
                outcome = await _importer.ImportAsync(new ImportRequest(sub, destRoot, relFolder, torrentRoot, DryRun: false, job.Id, name), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new ImportOutcome(ImportAction.Failed, "", false, ex.GetType().Name + ": " + Truncate(ex.Message, 300));
            }
            db.ImportRecords.Add(new ImportRecord
            {
                DownloadJobId = job.Id, SourcePath = sub, DestinationPath = outcome.DestinationPath,
                // Recorded as skipped when it did not import, so a subtitle never shows up as a failed import.
                Action = outcome.Success ? outcome.Action : ImportAction.Skipped, Success = true,
                Message = (outcome.Success ? "Subtitle: " : "Subtitle not imported: ") + outcome.Message, CreatedAt = _time.GetUtcNow(),
            });
        }
    }

    /// <summary>Upgrade settings for one item, or null when its profile does not allow upgrades.</summary>
    private sealed record UpgradeContext(string? RecycleRoot, HashSet<string> MovieKeys, Dictionary<string, HashSet<int>> EpisodeKeys)
    {
        /// <summary>Whether the file at this path is one this item's present files already include (for the episodes being imported).</summary>
        public bool Owns(string path, MediaItem media, List<int> episodeIds)
        {
            var key = LibraryPaths.Key(path, OperatingSystem.IsWindows());
            return media.MediaType == MediaType.Movie
                ? MovieKeys.Contains(key)
                : EpisodeKeys.TryGetValue(key, out var linked) && linked.Count > 0 && linked.All(episodeIds.Contains);
        }
    }

    private async Task<UpgradeContext?> UpgradeContextAsync(OneArrDbContext db, MediaItem media, CancellationToken ct)
    {
        var profile = await db.QualityProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == media.QualityProfileId, ct);
        if (profile is not { UpgradesAllowed: true }) return null;
        var recycle = await _settings.GetAsync(SettingKeys.RecycleBin, ct);
        var files = await db.MediaFiles.AsNoTracking().Include(f => f.EpisodeLinks)
            .Where(f => f.MediaItemId == media.Id && f.Status == MediaFileStatus.Present).ToListAsync(ct);
        return new UpgradeContext(recycle, files.Select(f => f.PathKey).ToHashSet(),
            files.ToDictionary(f => f.PathKey, f => f.EpisodeLinks.Select(l => l.EpisodeId).ToHashSet()));
    }

    /// <summary>
    /// After an upgrade imports, the files it replaces (for a movie: its other present files; for episodes: files whose every
    /// linked episode the new files cover) are moved to the recycle bin. Only when the profile allows upgrades and the recycle bin
    /// is usable; otherwise the old file is left where it is and the reason recorded. Nothing is ever deleted.
    /// </summary>
    private async Task RecycleReplacedFilesAsync(OneArrDbContext db, MediaItem media, DownloadJob job, List<(string Dest, List<int> Episodes)> imported, CancellationToken ct)
    {
        var upgrade = await UpgradeContextAsync(db, media, ct);
        if (upgrade is null || imported.Count == 0) return;
        var windows = OperatingSystem.IsWindows();
        var newKeys = imported.Select(i => LibraryPaths.Key(i.Dest, windows)).ToHashSet();
        var covered = imported.SelectMany(i => i.Episodes).ToHashSet();
        var candidates = await db.MediaFiles.Include(f => f.EpisodeLinks)
            .Where(f => f.MediaItemId == media.Id && f.Status == MediaFileStatus.Present).ToListAsync(ct);
        var replaced = candidates.Where(f => !newKeys.Contains(f.PathKey) && (media.MediaType == MediaType.Movie
            ? true
            : f.EpisodeLinks.Count > 0 && f.EpisodeLinks.All(l => covered.Contains(l.EpisodeId)))).ToList();
        var now = _time.GetUtcNow();
        foreach (var old in replaced)
        {
            string message;
            if (!File.Exists(old.Path)) continue;
            if (RecycleBin.Problem(upgrade.RecycleRoot, old.Path) is string problem)
            {
                message = "Old file kept in place after the upgrade: " + problem;
                db.ImportRecords.Add(new ImportRecord { DownloadJobId = job.Id, SourcePath = old.Path, DestinationPath = old.Path, Action = ImportAction.Recycled, Success = false, Message = message, CreatedAt = now });
                continue;
            }
            try
            {
                foreach (var sidecar in Subtitles.Sidecars(old.Path))
                    RecycleBin.Move(upgrade.RecycleRoot!, sidecar, now);
                var moved = RecycleBin.Move(upgrade.RecycleRoot!, old.Path, now);
                old.Status = MediaFileStatus.Recycled;
                db.MediaFileEpisodes.RemoveRange(old.EpisodeLinks);
                db.ImportRecords.Add(new ImportRecord { DownloadJobId = job.Id, SourcePath = old.Path, DestinationPath = moved, Action = ImportAction.Recycled, Success = true, Message = "Replaced by an upgrade: old file moved to the recycle bin", CreatedAt = now });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                db.ImportRecords.Add(new ImportRecord { DownloadJobId = job.Id, SourcePath = old.Path, DestinationPath = old.Path, Action = ImportAction.Recycled, Success = false, Message = "Old file kept in place: " + Truncate(ex.Message, 300), CreatedAt = now });
            }
        }
    }

    private async Task<ImportRunSummary> FailJobAsync(OneArrDbContext db, DownloadJob job, string error, CancellationToken ct)
    {
        var tracked = await db.DownloadJobs.FirstAsync(j => j.Id == job.Id, ct);
        tracked.Status = DownloadStatus.Failed;
        tracked.ImportFailed = true;
        tracked.Error = error;
        tracked.UpdatedAt = _time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return new ImportRunSummary(0, 0, 1, 0, error);
    }

    /// <summary>Retries a failed import by applying its latest stored preview. A retry without a
    /// preview is refused: the operator previews first, then retries, so a retry can never import
    /// around the preview-and-confirmation model. A stale preview surfaces as
    /// StalePreviewException (the endpoint turns that into a 409 with a fresh preview).
    /// Any status other than Failed + ImportFailed is refused.</summary>
    public async Task<ImportRunSummary> RetryImportAsync(int jobId, CancellationToken ct)
    {
        var mediaRoot = await _settings.GetAsync(SettingKeys.MediaRoot, ct);
        var torrentRoot = await _settings.GetAsync(SettingKeys.TorrentRoot, ct);
        if (string.IsNullOrWhiteSpace(mediaRoot) || string.IsNullOrWhiteSpace(torrentRoot))
            throw new ArgumentException("Set the media root and torrent root paths in Settings before importing");
        await using var db = await _db.CreateDbContextAsync(ct);
        var job = await db.DownloadJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct)
            ?? throw new ArgumentException("Download job not found");
        if (job.Status != DownloadStatus.Failed || !job.ImportFailed)
            throw new ArgumentException("Only a failed import can be retried");
        var preview = await db.ImportPreviews.Where(p => p.DownloadJobId == jobId).OrderByDescending(p => p.Id).FirstOrDefaultAsync(ct)
            ?? throw new ArgumentException("Generate an import preview for this download first; retry applies the latest preview");
        var before = (await db.ImportRecords.Where(r => r.DownloadJobId == jobId).Select(r => r.Id).ToListAsync(ct)).ToHashSet();
        await ApplyPreviewAsync(jobId, preview.Id, ct);
        await using var afterDb = await _db.CreateDbContextAsync(ct);
        var fresh = await afterDb.ImportRecords.Where(r => r.DownloadJobId == jobId && !before.Contains(r.Id)).ToListAsync(ct);
        var imported = fresh.Count(r => r.Success && r.Action is ImportAction.Hardlink or ImportAction.Copy or ImportAction.Skipped);
        var failed = fresh.Count(r => !r.Success && r.Action == ImportAction.Failed);
        var unmatched = fresh.Count(r => r.Action == ImportAction.Unmatched);
        var deferred = fresh.Any(r => r.Action == ImportAction.Deferred);
        var msg = $"Retried import: {imported} file(s) imported, {failed} failed";
        if (unmatched > 0) msg += $", {unmatched} imported but unmatched to any episode";
        if (deferred) msg += "; some files deferred";
        return new ImportRunSummary(0, imported, failed, 0, msg);
    }

    /// <summary>Bulk import for production: applies ONLY the explicitly confirmed (job, preview)
    /// pairs. A stored preview that was merely inspected is never applied by this path — without
    /// confirmation and at least one pair, nothing is applied at all. Each pair goes through the
    /// same stale-checked apply as the per-job endpoint, so a changed plan is refused, not run.</summary>
    public async Task<BulkApplyResult> ApplySelectedAsync(bool confirmed, List<BulkApproval> approvals, CancellationToken ct)
    {
        if (!confirmed)
            throw new ArgumentException("Bulk import requires explicit confirmation with specific approved previews");
        if (approvals is null || approvals.Count == 0)
            throw new ArgumentException("Bulk import requires at least one approved preview (jobId + previewId pair); previewing alone never authorizes an import");
        var mediaRoot = await _settings.GetAsync(SettingKeys.MediaRoot, ct);
        var torrentRoot = await _settings.GetAsync(SettingKeys.TorrentRoot, ct);
        if (string.IsNullOrWhiteSpace(mediaRoot) || string.IsNullOrWhiteSpace(torrentRoot))
            throw new ArgumentException("Set the media root and torrent root paths in Settings before importing");
        int applied = 0, stale = 0, failed = 0;
        foreach (var approval in approvals)
        {
            try
            {
                await ApplyPreviewAsync(approval.JobId, approval.PreviewId, ct);
                await using var check = await _db.CreateDbContextAsync(ct);
                var after = await check.DownloadJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == approval.JobId, ct);
                if (after is not null && after.Status == DownloadStatus.Failed && after.ImportFailed) failed++;
                else applied++;
            }
            catch (StalePreviewException) { stale++; }
            catch (ArgumentException) { failed++; }
        }
        var msg = $"Applied {applied} approved preview(s); {stale} skipped (preview stale — re-preview first); {failed} failed";
        return new BulkApplyResult(applied, stale, failed, msg);
    }

    private async Task MarkHaveFileAsync(OneArrDbContext db, DownloadJob job, MediaItem media, HashSet<int> matchedEpisodeIds, CancellationToken ct)
    {
        if (media.MediaType == MediaType.Movie)
        {
            var item = await db.MediaItems.FirstOrDefaultAsync(m => m.Id == media.Id, ct);
            if (item is not null) item.HasFile = true;
            return;
        }
        // Series: mark exactly the episodes the imported files actually cover. A single-episode job
        // marks its episode even when the file name does not parse (the job is the association);
        // a pack marks every parsed episode that exists. Nothing else is ever marked, and
        // Monitored flags are never touched here.
        var ids = matchedEpisodeIds.Count > 0 ? matchedEpisodeIds : job.EpisodeId is int eid ? new HashSet<int> { eid } : new HashSet<int>();
        if (ids.Count == 0) return;
        var episodes = await db.Episodes.Where(e => ids.Contains(e.Id)).ToListAsync(ct);
        foreach (var ep in episodes) ep.HasFile = true;
    }

    /// <summary>Episodes a file covers, by filename (S01E02, ranges, 1x02). Only episodes that exist
    /// for this series count; anything else is unmatched, never guessed.</summary>
    private static List<int> MatchedEpisodes(OneArrDbContext db, MediaItem media, DownloadJob job, string file)
    {
        if (media.MediaType != MediaType.Series) return [];
        if (job.EpisodeId is int eid) return [eid];
        var parsed = LibraryMatcher.ParseEpisodes(Path.GetFileName(file));
        if (parsed.Count == 0) return [];
        var episodes = db.Episodes.AsNoTracking().Where(e => e.MediaItemId == media.Id).ToList();
        return parsed
            .Select(p => episodes.FirstOrDefault(e => e.SeasonNumber == p.Season && e.EpisodeNumber == p.Number)?.Id)
            .Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
    }

    // ---- Import preview ----

    /// <summary>Plans an import without touching disk beyond reads (sizes, times, dest-exists hash
    /// checks). The returned preview is stored so an apply can prove it is still current.</summary>
    public async Task<ImportPreviewDto> PreviewImportAsync(int jobId, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var (job, plans) = await PlanJobAsync(db, jobId, ct);
        var fingerprint = Fingerprint(plans);
        var preview = new ImportPreview { DownloadJobId = job.Id, Fingerprint = fingerprint, PlansJson = JsonSerializer.Serialize(plans), CreatedAt = _time.GetUtcNow() };
        db.ImportPreviews.Add(preview);
        await db.SaveChangesAsync(ct);
        return new ImportPreviewDto(preview.Id, job.Id, preview.CreatedAt, plans, fingerprint);
    }

    public async Task<ImportPreviewDto> ApplyPreviewAsync(int jobId, int previewId, CancellationToken ct)
    {
        var mediaRoot = await _settings.GetAsync(SettingKeys.MediaRoot, ct);
        var torrentRoot = await _settings.GetAsync(SettingKeys.TorrentRoot, ct);
        if (string.IsNullOrWhiteSpace(mediaRoot) || string.IsNullOrWhiteSpace(torrentRoot))
            throw new ArgumentException("Set the media root and torrent root paths in Settings before importing");
        await using var db = await _db.CreateDbContextAsync(ct);
        var preview = await db.ImportPreviews.FirstOrDefaultAsync(p => p.Id == previewId && p.DownloadJobId == jobId, ct)
            ?? throw new ArgumentException("Import preview not found for this download");
        var stored = JsonSerializer.Deserialize<List<ImportPlanDto>>(preview.PlansJson) ?? [];
        if (stored.Count == 0) throw new ArgumentException("Cannot apply an empty import preview");
        var (job, fresh) = await PlanJobAsync(db, jobId, ct);
        var freshBySource = fresh.ToDictionary(p => p.SourcePath, StringComparer.OrdinalIgnoreCase);

        // Stale check: every previewed file must still plan to the same destination with the same
        // size, last-write time (via the fingerprint), and action. New files since the preview are
        // deliberately NOT imported by this apply; they need their own preview.
        var mismatch = false;
        foreach (var plan in stored)
        {
            if (!freshBySource.TryGetValue(plan.SourcePath, out var now) || now.DestinationPath != plan.DestinationPath || now.SizeBytes != plan.SizeBytes || now.LastWriteUtcTicks != plan.LastWriteUtcTicks || now.PlannedAction != plan.PlannedAction || !now.MatchedEpisodeIds.SequenceEqual(plan.MatchedEpisodeIds))
            {
                mismatch = true;
                break;
            }
        }
        if (mismatch || stored.Count != fresh.Count || Fingerprint(stored) != preview.Fingerprint)
        {
            var freshDto = new ImportPreviewDto(0, job.Id, _time.GetUtcNow(), fresh, Fingerprint(fresh));
            throw new StalePreviewException(freshDto);
        }

        // Execute exactly the previewed plans. Rejected/deferred plans are recorded, not executed.
        var media = await db.MediaItems.AsNoTracking().FirstAsync(m => m.Id == job.MediaItemId, ct);
        var relFolder = RelativeFolder(media, job, db);
        string destRoot;
        try { destRoot = SafeImporter.CanonicalUnder(mediaRoot, media.RootFolder); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ArgumentException("Root folder is outside the configured media root");
        }
        int imported = 0, failed = 0, unmatched = 0;
        var probeKeys = new List<string>();
        var jobFailed = false;
        var jobDeferred = false;
        var matchedEpisodeIds = new HashSet<int>();
        var importedFiles = new List<(string Dest, List<int> Episodes)>();
        foreach (var plan in stored)
        {
            if (plan.PlannedAction is "reject" or "defer")
            {
                db.ImportRecords.Add(new ImportRecord
                {
                    DownloadJobId = job.Id, SourcePath = plan.SourcePath, DestinationPath = plan.DestinationPath ?? "",
                    Action = plan.PlannedAction == "defer" ? ImportAction.Deferred : ImportAction.Failed,
                    Success = false, Message = plan.Reason, CreatedAt = _time.GetUtcNow(),
                });
                if (plan.PlannedAction == "defer") jobDeferred = true; else { jobFailed = true; failed++; }
                continue;
            }
            ImportOutcome outcome;
            string? movedAside = null;
            var movedSidecars = new List<(string From, string To)>();
            try
            {
                if (string.IsNullOrWhiteSpace(plan.DestinationPath))
                    throw new ArgumentException("The approved import plan has no destination");
                if (plan.ReplacesExisting && File.Exists(plan.DestinationPath))
                {
                    var recycle = await _settings.GetAsync(SettingKeys.RecycleBin, ct);
                    foreach (var sidecar in Subtitles.Sidecars(plan.DestinationPath))
                        movedSidecars.Add((sidecar, RecycleBin.Move(recycle!, sidecar, _time.GetUtcNow())));
                    movedAside = RecycleBin.Move(recycle!, plan.DestinationPath, _time.GetUtcNow());
                    db.ImportRecords.Add(new ImportRecord { DownloadJobId = job.Id, SourcePath = plan.DestinationPath, DestinationPath = movedAside,
                        Action = ImportAction.Recycled, Success = true, Message = "Replaced by an upgrade: old file moved to the recycle bin", CreatedAt = _time.GetUtcNow() });
                }
                outcome = await _importer.ImportAsync(new ImportRequest(plan.SourcePath, destRoot, relFolder,
                    torrentRoot, DryRun: false, job.Id, Path.GetFileName(plan.DestinationPath)), ct);
                if (!string.Equals(outcome.DestinationPath, plan.DestinationPath,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new ArgumentException("Importer destination no longer matches the approved preview");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new ImportOutcome(ImportAction.Failed, "", false, ex.GetType().Name + ": " + Truncate(ex.Message, 500));
            }
            if (!outcome.Success && movedAside is not null && !File.Exists(plan.DestinationPath!))
            {
                // The upgrade did not import: put the old file back exactly where it was.
                File.Move(movedAside, plan.DestinationPath!, overwrite: false);
                foreach (var (from, to) in movedSidecars.Where(m => !File.Exists(m.From)))
                    File.Move(to, from, overwrite: false);
                db.ImportRecords.Add(new ImportRecord { DownloadJobId = job.Id, SourcePath = movedAside, DestinationPath = plan.DestinationPath!,
                    Action = ImportAction.Recycled, Success = true, Message = "Upgrade failed: old file moved back from the recycle bin", CreatedAt = _time.GetUtcNow() });
            }
            db.ImportRecords.Add(new ImportRecord
            {
                DownloadJobId = job.Id, SourcePath = plan.SourcePath, DestinationPath = outcome.DestinationPath,
                Action = outcome.Action, Success = outcome.Success, Message = outcome.Message, CreatedAt = _time.GetUtcNow(),
            });
            if (outcome.Action == ImportAction.Deferred) { jobDeferred = true; continue; }
            if (!outcome.Success) { jobFailed = true; failed++; continue; }
            if (outcome.Action is ImportAction.Hardlink or ImportAction.Copy or ImportAction.Skipped)
            {
                imported++;
                foreach (var ep in plan.MatchedEpisodeIds) matchedEpisodeIds.Add(ep);
                importedFiles.Add((outcome.DestinationPath, plan.MatchedEpisodeIds));
                await ImportSubtitlesAsync(db, job, plan.SourcePath, outcome.DestinationPath, stored.Count(p => p.PlannedAction is not ("reject" or "defer")) == 1, destRoot, relFolder, torrentRoot, ct);
                if (media.MediaType == MediaType.Series && job.EpisodeId is null && plan.MatchedEpisodeIds.Count == 0)
                {
                    unmatched++;
                    await AddUnmatchedRecordAsync(db, job.Id, plan.SourcePath, outcome.DestinationPath, ct);
                }
            }
        }
        if (!jobDeferred)
        {
            var tracked = await db.DownloadJobs.FirstAsync(j => j.Id == job.Id, ct);
            tracked.UpdatedAt = _time.GetUtcNow();
            if (jobFailed)
            {
                tracked.Status = DownloadStatus.Failed;
                tracked.ImportFailed = true;
                tracked.Error = "One or more files failed to import; see import records";
            }
            else
            {
                await RecycleReplacedFilesAsync(db, media, job, importedFiles, ct);
                await MarkHaveFileAsync(db, job, media, matchedEpisodeIds, ct);
                await LinkImportedFilesAsync(db, media, importedFiles, ct, job.ReleaseTitle, probeKeys);
                if (unmatched > 0)
                {
                    tracked.Status = DownloadStatus.Completed;
                    tracked.ImportFailed = false;
                    tracked.Error = $"{unmatched} file(s) imported but unmatched to any episode; see import records";
                }
                else
                {
                    tracked.Status = DownloadStatus.Imported;
                    tracked.ImportFailed = false;
                    tracked.Error = null;
                }
            }
        }
        await db.SaveChangesAsync(ct);
        // As in bulk import: probing queues after the save and never blocks or fails the import.
        _probe?.QueueProbeKeys(probeKeys);
        return new ImportPreviewDto(preview.Id, job.Id, preview.CreatedAt, stored, preview.Fingerprint);
    }

    private async Task<(DownloadJob Job, List<ImportPlanDto> Plans)> PlanJobAsync(OneArrDbContext db, int jobId, CancellationToken ct)
    {
        var job = await db.DownloadJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct)
            ?? throw new ArgumentException("Download job not found");
        // Only a download that completed can be previewed: Completed, or Failed with ImportFailed
        // (a completed download whose import failed, previewed for retry). Queued, downloading,
        // missing, download-failed, and already-imported jobs are refused.
        if (job.Status != DownloadStatus.Completed && !(job.Status == DownloadStatus.Failed && job.ImportFailed))
            throw new ArgumentException("Only a completed download can be previewed");
        var mediaRoot = await _settings.GetAsync(SettingKeys.MediaRoot, ct);
        var torrentRoot = await _settings.GetAsync(SettingKeys.TorrentRoot, ct);
        if (string.IsNullOrWhiteSpace(mediaRoot) || string.IsNullOrWhiteSpace(torrentRoot))
            throw new ArgumentException("Set the media root and torrent root paths in Settings before importing");
        var media = await db.MediaItems.AsNoTracking().FirstOrDefaultAsync(m => m.Id == job.MediaItemId, ct)
            ?? throw new ArgumentException("The media item for this download no longer exists");
        if (string.IsNullOrWhiteSpace(job.ContentPath))
            throw new ArgumentException("This download has no content path recorded");
        string destRoot;
        try { destRoot = SafeImporter.CanonicalUnder(mediaRoot, media.RootFolder); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ArgumentException("Root folder is outside the configured media root");
        }
        var relFolder = RelativeFolder(media, job, db);
        var contentPath = await ResolveContentPathAsync(job, torrentRoot, ct);
        RequireVisibleContent(contentPath, torrentRoot);
        var listing = DescribeContent(contentPath, torrentRoot);
        var files = listing.Importable;
        var plans = new List<ImportPlanDto>();
        var episodes = media.MediaType == MediaType.Series
            ? await db.Episodes.AsNoTracking().Where(e => e.MediaItemId == media.Id).ToListAsync(ct)
            : new List<Episode>();
        var rename = await _settings.GetBoolAsync(SettingKeys.RenameOnImport, false, ct);
        var template = rename
            ? await _settings.GetAsync(media.MediaType == MediaType.Movie
                ? SettingKeys.MovieNamingTemplate : SettingKeys.SeriesNamingTemplate, ct)
            : null;
        template ??= media.MediaType == MediaType.Movie ? MediaNaming.MovieTemplate : MediaNaming.EpisodeTemplate;
        var upgrade = await UpgradeContextAsync(db, media, ct);
        foreach (var file in files)
        {
            plans.Add(await PlanFileAsync(file, destRoot, relFolder, torrentRoot,
                media, job, episodes, rename, template, ct, upgrade));
        }
        // Two distinct source files must never target one filename, even when
        // the destination did not exist during preview.
        var conflicts = plans.Where(p => p.DestinationPath is not null)
            .GroupBy(p => p.DestinationPath!, OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Where(g => g.Count() > 1).SelectMany(g => g).Select(p => p.SourcePath).ToHashSet();
        if (conflicts.Count > 0)
            plans = plans.Select(p => conflicts.Contains(p.SourcePath)
                ? Reject(p.SourcePath, p.DestinationPath, p.SizeBytes, p.LastWriteUtcTicks,
                    p.MatchedEpisodeIds, p.MatchedEpisodeLabels,
                    "Multiple source files would resolve to the same destination; change the naming template", conflict: true)
                : p).ToList();
        if (plans.Count == 0)
            throw new ArgumentException(listing.Explain() + ". Nothing to preview");
        return (job, plans);
    }

    private async Task<ImportPlanDto> PlanFileAsync(string file, string destRoot, string relFolder,
        string torrentRoot, MediaItem media, DownloadJob job, List<Episode> episodes,
        bool rename, string template, CancellationToken ct, UpgradeContext? upgrade = null)
    {
        var labels = new List<int>();
        var labelTexts = new List<string>();
        if (media.MediaType == MediaType.Series)
        {
            if (job.EpisodeId is int eid)
            {
                var ep = episodes.FirstOrDefault(e => e.Id == eid);
                if (ep is not null) { labels.Add(ep.Id); labelTexts.Add($"S{ep.SeasonNumber:00}E{ep.EpisodeNumber:00}"); }
            }
            else
            {
                foreach (var p in LibraryMatcher.ParseEpisodes(Path.GetFileName(file)))
                {
                    var ep = episodes.FirstOrDefault(e => e.SeasonNumber == p.Season && e.EpisodeNumber == p.Number);
                    if (ep is not null) { labels.Add(ep.Id); labelTexts.Add($"S{ep.SeasonNumber:00}E{ep.EpisodeNumber:00}"); }
                }
            }
        }
        // A series pack file with no episode match must say so in the preview: it will import
        // without linking an episode, and the job will stay unresolved rather than fully Imported.
        var unmatchedNote = media.MediaType == MediaType.Series && job.EpisodeId is null && labels.Count == 0
            ? " (no episode matched; will import without linking an episode)" : "";
        string? dest = null;
        try
        {
            var source = SafeImporter.CanonicalUnder(torrentRoot, file);
            SafeImporter.RequireNoLinksBelow(torrentRoot, source);
            var fileName = Path.GetFileName(source);
            if (rename)
            {
                if (media.MediaType == MediaType.Series && labels.Count != 1)
                    throw new ArgumentException("Episode naming requires exactly one matched episode; review this pack manually");
                var episode = media.MediaType == MediaType.Series
                    ? episodes.Single(e => e.Id == labels[0]) : null;
                var parsed = new ReleaseParser().Parse(job.ReleaseTitle);
                var quality = parsed.Resolution is int resolution ? $"{resolution}p" : null;
                fileName = MediaNaming.Preview(new MediaNaming.Request(
                    media.MediaType == MediaType.Movie ? "movie" : "series",
                    template, media.Title, fileName, media.Year,
                    episode?.SeasonNumber, episode?.EpisodeNumber, episode?.Title, quality));
            }
            dest = SafeImporter.PlanDestination(destRoot, relFolder, fileName);
            SafeImporter.RequireNoLinksBelow(destRoot, dest);
            var info = new FileInfo(source);
            if (!info.Exists) return Reject(file, dest, 0, 0, labels, labelTexts, "Source file does not exist");
            if (info.LinkTarget is not null) return Reject(file, dest, info.Length, info.LastWriteTimeUtc.Ticks, labels, labelTexts, "Refusing to import a symbolic link");
            if (_quietPeriod > TimeSpan.Zero && DateTime.UtcNow - info.LastWriteTimeUtc < _quietPeriod)
                return new ImportPlanDto(file, dest, info.Length, info.LastWriteTimeUtc.Ticks, Path.GetExtension(file), "defer", $"Source changed within the last {_quietPeriod.TotalSeconds:0} s; will retry", false, SafeImporter.IsSameVolume(source, dest), labels, labelTexts);
            if (File.Exists(dest))
            {
                if (await SafeImporter.SameContentAsync(source, dest, ct))
                    return new ImportPlanDto(file, dest, info.Length, info.LastWriteTimeUtc.Ticks, Path.GetExtension(file), "skip", "Already imported with identical content" + unmatchedNote, false, SafeImporter.IsSameVolume(source, dest), labels, labelTexts);
                // An upgrade whose new name equals the current file's name: the current file is moved to the recycle bin
                // first (and moved back if the import fails). Only for a file this item already owns.
                if (upgrade is not null && upgrade.Owns(dest, media, labels) && RecycleBin.Problem(upgrade.RecycleRoot, dest) is null)
                {
                    var same = SafeImporter.IsSameVolume(source, dest);
                    return new ImportPlanDto(file, dest, info.Length, info.LastWriteTimeUtc.Ticks, Path.GetExtension(file), same ? "hardlink" : "copy",
                        "Upgrade: replaces the current file, which is moved to the recycle bin" + unmatchedNote, false, same, labels, labelTexts, ReplacesExisting: true);
                }
                return Reject(file, dest, info.Length, info.LastWriteTimeUtc.Ticks, labels, labelTexts, "Destination exists with different content; not overwriting", conflict: true);
            }
            var sameVolume = SafeImporter.IsSameVolume(source, dest);
            if (!sameVolume && CopySpaceGuard.CopyProblem(dest, info.Length) is string spaceError)
                return Reject(file, dest, info.Length, info.LastWriteTimeUtc.Ticks,
                    labels, labelTexts, spaceError);
            return new ImportPlanDto(file, dest, info.Length, info.LastWriteTimeUtc.Ticks, Path.GetExtension(file), sameVolume ? "hardlink" : "copy", (sameVolume ? "Hardlink on the same volume" : "Copy to a different volume (verified, SHA-256)") + unmatchedNote, false, sameVolume, labels, labelTexts);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException or IOException)
        {
            return Reject(file, dest, 0, 0, labels, labelTexts, ex.Message);
        }
    }

    private static ImportPlanDto Reject(string file, string? dest, long size, long ticks, List<int> labels, List<string> labelTexts, string reason, bool conflict = false) =>
        new(file, dest, size, ticks, Path.GetExtension(file), "reject", reason, conflict, false, labels, labelTexts);

    private static string Fingerprint(List<ImportPlanDto> plans)
    {
        var lines = plans.OrderBy(p => p.SourcePath, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"{p.SourcePath}|{p.SizeBytes}|{p.LastWriteUtcTicks}|{p.DestinationPath}|{p.PlannedAction}|{string.Join(",", p.MatchedEpisodeIds)}");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string RelativeFolder(MediaItem media, DownloadJob job, OneArrDbContext db)
    {
        var title = MediaService.SafeFolderName(media.Title);
        if (media.MediaType == MediaType.Movie)
            return media.Year is int y ? $"{title} ({y})" : title;

        var season = job.EpisodeId is int eid
            ? db.Episodes.AsNoTracking().Where(e => e.Id == eid).Select(e => e.SeasonNumber).FirstOrDefault()
            : new ReleaseParser().Parse(job.ReleaseTitle).Season ?? 1;
        return Path.Combine(title, $"Season {season:00}");
    }

    private async Task<string> ResolveContentPathAsync(DownloadJob job, string torrentRoot, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(job.ContentPath))
            throw new ArgumentException("Download content path is empty");
        if (job.DownloadClientId is not int clientId)
            return job.ContentPath;
        var json = await _settings.GetAsync(DownloadPathMapper.SettingsKey(clientId), ct);
        return string.IsNullOrWhiteSpace(json)
            ? job.ContentPath
            : DownloadPathMapper.Map(DownloadPathMapper.Read(json), job.ContentPath, torrentRoot);
    }

    /// <summary>
    /// A download folder OneArr cannot see is a configuration problem, not an empty download. Reporting it as "no media" hides the
    /// cause, so it is named here, with the setting that usually fixes it.
    /// </summary>
    public static void RequireVisibleContent(string contentPath, string torrentRoot)
    {
        var full = Path.GetFullPath(contentPath);
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new ArgumentException($"The download folder is not visible to OneArr: {full}. Check the download path mapping for this client in Settings.");
        // Files outside the torrent root are dropped silently when listed. Say so, with both paths, instead.
        var inside = true;
        try { SafeImporter.CanonicalUnder(torrentRoot, full); }
        catch { inside = false; }
        if (!inside)
            throw new ArgumentException($"The download folder {full} is outside the Torrent download root {Path.GetFullPath(torrentRoot)}. Set the Torrent download root in Settings (or the client's path mapping) so it contains the folder qBittorrent saves to.");
    }

    public static List<string> ListFiles(string contentPath, string torrentRoot) =>
        DescribeContent(contentPath, torrentRoot).Importable;

    /// <summary>
    /// Lists the importable files in a download and counts everything that was left out, so an empty result can say why:
    /// no files at all, no video files, only samples, files outside the torrent root, or a folder OneArr cannot read.
    /// The rules are unchanged: samples and files outside the root are never imported, and links are not followed.
    /// </summary>
    public static ContentListing DescribeContent(string contentPath, string torrentRoot)
    {
        var full = Path.GetFullPath(contentPath);
        var importable = new List<string>();
        int files = 0, videos = 0, samples = 0, outside = 0;
        var unreadable = false;

        IEnumerable<string> candidates;
        if (File.Exists(full))
        {
            candidates = [full];
        }
        else if (Directory.Exists(full))
        {
            // Enumeration below skips folders it cannot read without saying so. Probe the top folder so that case is reported.
            try
            {
                using var probe = Directory.EnumerateFileSystemEntries(full).GetEnumerator();
                probe.MoveNext();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                unreadable = true;
            }
            // Boundary-correct containment is checked per file below: a file under D:\Downloads2 must not pass a D:\Downloads
            // root. SafeImporter.CanonicalUnder appends the separator before comparing; a raw StartsWith would accept the sibling.
            candidates = Directory.EnumerateFiles(full, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint });
        }
        else
        {
            candidates = [];
        }

        foreach (var file in candidates)
        {
            files++;
            if (!SafeImporter.IsMediaFile(file)) continue;
            videos++;
            if (SampleFiles.IsSample(file)) { samples++; continue; }
            try { SafeImporter.CanonicalUnder(torrentRoot, file); }
            catch { outside++; continue; }
            importable.Add(file);
        }
        return new ContentListing(full, importable, files, videos, samples, outside, unreadable);
    }
}

/// <summary>What a download folder held, and why each left-out file was left out.</summary>
public sealed record ContentListing(string Path, List<string> Importable, int Files, int VideoFiles, int Samples, int OutsideRoot, bool Unreadable)
{
    /// <summary>A plain account of an empty result: the folder checked and what was found there.</summary>
    public string Explain()
    {
        var parts = new List<string>
        {
            $"No importable video in {Path}",
            $"{Files} file(s) found, {VideoFiles} video file(s), {Samples} skipped as samples, {OutsideRoot} outside the Torrent download root",
        };
        if (Unreadable)
            parts.Add("OneArr could not read this folder. Check that the account running OneArr can open it");
        else if (Files == 0)
            parts.Add("The folder is empty as OneArr sees it. Check that qBittorrent finished moving the files here");
        else if (VideoFiles == 0)
            parts.Add("None of the files is a video file OneArr imports");
        return string.Join(". ", parts);
    }
}
