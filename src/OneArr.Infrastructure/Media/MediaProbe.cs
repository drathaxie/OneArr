using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OneArr.Domain;
using OneArr.Infrastructure.Persistence;

namespace OneArr.Infrastructure.Media;

public sealed record AudioTrackInfo(string Codec, int? Channels, string? Language);
public sealed record SubtitleTrackInfo(string Codec, string? Language, bool Forced);

/// <summary>What ffprobe established about one file. Stored on the MediaFile row; the track
/// lists are stored as JSON (see MediaFile.AudioTracksJson).</summary>
public sealed record ProbeResult(string? VideoCodec, int? VideoWidth, int? VideoHeight,
    long? BitrateBps, double? DurationSeconds, string? Container,
    IReadOnlyList<AudioTrackInfo> AudioTracks, IReadOnlyList<SubtitleTrackInfo> SubtitleTracks,
    string? ColorTransfer = null)
{
    /// <summary>HDR10 (smpte2084 PQ) or HLG (arib-std-b67). Dolby Vision rides on an HDR10/HLG
    /// base layer in the files this sees, so the transfer check catches it too. Unknown (null,
    /// e.g. probed before this was captured) is not HDR — callers that must be sure re-probe.</summary>
    public bool IsHdr => ColorTransfer is "smpte2084" or "arib-std-b67";
}

public sealed class ProbeParseException : Exception
{
    public ProbeParseException(string message) : base(message) { }
}

/// <summary>Parses `ffprobe -show_streams -show_format -of json` output. Pure, so fixture JSON
/// covers it in tests. Missing pieces stay null/empty; only unusable output throws.</summary>
public static class FfprobeParser
{
    public static ProbeResult Parse(string json)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException) { throw new ProbeParseException("ffprobe returned output that could not be read"); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ProbeParseException("ffprobe returned output that could not be read");

            string? container = null;
            long? bitrate = null;
            double? duration = null;
            if (root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object)
            {
                // format_name can list several ("matroska,webm"); the first is the container.
                container = Text(format, "format_name")?.Split(',')[0].Trim();
                if (string.IsNullOrEmpty(container)) container = null;
                bitrate = Long(format, "bit_rate");
                duration = Double(format, "duration");
            }

            string? videoCodec = null;
            string? colorTransfer = null;
            int? width = null, height = null;
            var audio = new List<AudioTrackInfo>();
            var subtitles = new List<SubtitleTrackInfo>();
            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    var kind = Text(stream, "codec_type");
                    var codec = Text(stream, "codec_name") ?? "unknown";
                    switch (kind)
                    {
                        case "video" when videoCodec is null && !IsAttachedPicture(stream):
                            videoCodec = codec;
                            colorTransfer = Text(stream, "color_transfer");
                            width = Int(stream, "width");
                            height = Int(stream, "height");
                            break;
                        case "audio":
                            audio.Add(new AudioTrackInfo(codec, Int(stream, "channels"), Language(stream)));
                            break;
                        case "subtitle":
                            subtitles.Add(new SubtitleTrackInfo(codec, Language(stream), DispositionFlag(stream, "forced")));
                            break;
                    }
                }
            }

            if (container is null && videoCodec is null && audio.Count == 0)
                throw new ProbeParseException("ffprobe found no media streams in the file");
            return new ProbeResult(videoCodec, width, height, bitrate, duration, container, audio, subtitles, colorTransfer);
        }
    }

    private static bool IsAttachedPicture(JsonElement stream) => DispositionFlag(stream, "attached_pic");

    private static bool DispositionFlag(JsonElement stream, string flag) =>
        stream.TryGetProperty("disposition", out var disposition) &&
        disposition.ValueKind == JsonValueKind.Object &&
        disposition.TryGetProperty(flag, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n != 0;

    private static string? Language(JsonElement stream)
    {
        if (stream.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
        {
            var language = Text(tags, "language");
            // ffprobe reports "und" for untagged tracks; that is the absence of a language, not one.
            if (!string.IsNullOrWhiteSpace(language) && !language.Equals("und", StringComparison.OrdinalIgnoreCase))
                return language;
        }
        return null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Int(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)) return n;
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static long? Long(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n)) return n;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static double? Double(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n)) return n;
        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }
}

/// <summary>Backfill progress for the Settings UI to poll.</summary>
public sealed record ProbeBackfillState(bool Running, int Total, int Done, int Failed,
    string? Message, DateTimeOffset? StartedUtc, DateTimeOffset? FinishedUtc);

public sealed record ProbeCounts(int Present, int Probed, int Unprobed, int Failed);
public sealed record ProbeFailure(int MediaFileId, string Path, string Error, DateTimeOffset? ProbedAtUtc);

/// <summary>
/// Runs ffprobe over library files and stores the result on the MediaFile row. Probing only
/// ever reads the media file. It never fails or blocks the scan/import that triggered it:
/// triggers queue in the background, and every failure is recorded as the row's ProbeError
/// (a library-health signal) instead of propagating. When ffprobe is not installed, files are
/// left unprobed — not failed — so the backfill picks them up once ffmpeg exists.
///
/// The backfill re-queries unprobed Present rows in batches, so it is resumable by simply
/// running it again after a restart or a cancel; no job state needs to survive.
/// </summary>
public sealed class MediaProbeService
{
    private const int Concurrency = 3;
    private const int BatchSize = 200;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions TrackJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IDbContextFactory<OneArrDbContext> _db;
    private readonly FfmpegToolsService _tools;
    private readonly IProcessRunner _runner;
    private readonly TimeProvider _time;
    private readonly ILogger<MediaProbeService> _log;

    private readonly object _stateLock = new();
    private ProbeBackfillState _backfill = new(false, 0, 0, 0, null, null, null);
    private CancellationTokenSource? _backfillCancel;
    private Task _queued = Task.CompletedTask;

    public MediaProbeService(IDbContextFactory<OneArrDbContext> db, FfmpegToolsService tools,
        IProcessRunner runner, TimeProvider time, ILogger<MediaProbeService> log)
    {
        _db = db;
        _tools = tools;
        _runner = runner;
        _time = time;
        _log = log;
    }

    public ProbeBackfillState BackfillState
    {
        get { lock (_stateLock) return _backfill; }
    }

    private void SetBackfill(ProbeBackfillState state)
    {
        lock (_stateLock) _backfill = state;
    }

    /// <summary>Queues probing after a scan apply or import. Returns immediately; the work runs
    /// in the background and any failure lands on the row, never on the caller.</summary>
    public void QueueProbe(IReadOnlyCollection<int> mediaFileIds)
    {
        if (mediaFileIds.Count == 0) return;
        var ids = mediaFileIds.Distinct().ToList();
        Enqueue(() => ProbeFilesAsync(ids, CancellationToken.None));
    }

    /// <summary>Same queue, addressed by PathKey: import links rows in a context it does not
    /// save itself, so ids do not exist yet when the trigger is recorded. Callers queue after
    /// their save; keys resolve to whatever rows are still unprobed then.</summary>
    public void QueueProbeKeys(IReadOnlyCollection<string> pathKeys)
    {
        if (pathKeys.Count == 0) return;
        var keys = pathKeys.Distinct().ToList();
        Enqueue(async () =>
        {
            await using var db = await _db.CreateDbContextAsync(CancellationToken.None);
            var ids = await db.MediaFiles.AsNoTracking()
                .Where(f => keys.Contains(f.PathKey) && f.ProbedAtUtc == null)
                .Select(f => f.Id).ToListAsync(CancellationToken.None);
            await ProbeFilesAsync(ids, CancellationToken.None);
        });
    }

    private void Enqueue(Func<Task> work)
    {
        lock (_stateLock)
        {
            var previous = _queued;
            _queued = Task.Run(async () =>
            {
                try { await previous; } catch (Exception) { /* earlier batch already logged */ }
                try { await work(); }
                catch (Exception ex) { _log.LogWarning(ex, "Background probing failed"); }
            });
        }
    }

    /// <summary>Completes when everything queued so far has finished. For tests and shutdown.</summary>
    public Task WhenQueueIdleAsync()
    {
        lock (_stateLock) return _queued;
    }

    /// <summary>Probes the given rows with bounded concurrency. Returns how many were probed
    /// (success or recorded failure); 0 when ffprobe is unavailable and nothing was touched.</summary>
    public async Task<int> ProbeFilesAsync(IReadOnlyCollection<int> mediaFileIds, CancellationToken ct)
    {
        var ffprobe = await _tools.FindToolPathAsync("ffprobe", ct);
        if (ffprobe is null) return 0;
        var done = 0;
        using var gate = new SemaphoreSlim(Concurrency);
        var tasks = mediaFileIds.Select(async id =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (await ProbeOneAsync(id, ffprobe, ct)) Interlocked.Increment(ref done);
            }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks);
        return done;
    }

    /// <summary>Probes one row. False when the row is gone or not Present; a probe failure is
    /// recorded on the row and still counts as probed.</summary>
    public async Task<bool> ProbeOneAsync(int mediaFileId, string ffprobePath, CancellationToken ct)
    {
        string path;
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            var row = await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == mediaFileId, ct);
            if (row is null || row.Status != MediaFileStatus.Present) return false;
            path = row.Path;
        }

        ProbeResult? result = null;
        string? error = null;
        try
        {
            var run = await _runner.RunAsync(ffprobePath,
                ["-v", "error", "-show_streams", "-show_format", "-of", "json", path], ProbeTimeout, ct);
            if (run.TimedOut) error = "ffprobe timed out reading the file";
            else if (!run.Success) error = FirstLine(run.StdErr) ?? $"ffprobe exited with code {run.ExitCode}";
            else result = FfprobeParser.Parse(run.StdOut);
        }
        catch (ProbeParseException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = "Probing failed: " + ex.Message;
        }

        await using var write = await _db.CreateDbContextAsync(CancellationToken.None);
        var file = await write.MediaFiles.FirstOrDefaultAsync(f => f.Id == mediaFileId, CancellationToken.None);
        if (file is null) return false;
        file.ProbedAtUtc = _time.GetUtcNow();
        if (result is not null)
        {
            file.VideoCodec = result.VideoCodec;
            file.VideoWidth = result.VideoWidth;
            file.VideoHeight = result.VideoHeight;
            file.BitrateBps = result.BitrateBps;
            file.DurationSeconds = result.DurationSeconds;
            file.Container = result.Container;
            file.ColorTransfer = result.ColorTransfer;
            file.AudioTracksJson = JsonSerializer.Serialize(result.AudioTracks, TrackJson);
            file.SubtitleTracksJson = JsonSerializer.Serialize(result.SubtitleTracks, TrackJson);
            file.ProbeError = null;
        }
        else
        {
            // A failed probe clears stale stream data: what was there before no longer describes the file.
            file.VideoCodec = null;
            file.VideoWidth = null;
            file.VideoHeight = null;
            file.BitrateBps = null;
            file.DurationSeconds = null;
            file.Container = null;
            file.ColorTransfer = null;
            file.AudioTracksJson = null;
            file.SubtitleTracksJson = null;
            file.ProbeError = Truncate(error ?? "ffprobe failed", 500);
        }
        await write.SaveChangesAsync(CancellationToken.None);
        return true;
    }

    /// <summary>Clears probe results when the file at a path changed size (replaced), so stale
    /// stream data never describes the new file and the next trigger/backfill re-probes it.
    /// Called by scan apply and import before they overwrite SizeBytes.</summary>
    public static void ClearIfSizeChanged(MediaFile row, long newSizeBytes)
    {
        if (row.SizeBytes == newSizeBytes) return;
        row.VideoCodec = null;
        row.VideoWidth = null;
        row.VideoHeight = null;
        row.BitrateBps = null;
        row.DurationSeconds = null;
        row.Container = null;
        row.ColorTransfer = null;
        row.AudioTracksJson = null;
        row.SubtitleTracksJson = null;
        row.ProbedAtUtc = null;
        row.ProbeError = null;
    }

    public async Task<ProbeCounts> GetCountsAsync(CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var present = db.MediaFiles.Where(f => f.Status == MediaFileStatus.Present);
        return new ProbeCounts(
            await present.CountAsync(ct),
            await present.CountAsync(f => f.ProbedAtUtc != null && f.ProbeError == null, ct),
            await present.CountAsync(f => f.ProbedAtUtc == null, ct),
            await present.CountAsync(f => f.ProbeError != null, ct));
    }

    /// <summary>Probe failures as a library-health list: corrupt or unreadable files, newest first.</summary>
    public async Task<(int Count, IReadOnlyList<ProbeFailure> Failures)> GetFailuresAsync(int limit, CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var query = db.MediaFiles.AsNoTracking()
            .Where(f => f.Status == MediaFileStatus.Present && f.ProbeError != null);
        var count = await query.CountAsync(ct);
        // Sorted in memory: SQLite cannot ORDER BY DateTimeOffset.
        var failures = (await query
            .Select(f => new ProbeFailure(f.Id, f.Path, f.ProbeError!, f.ProbedAtUtc))
            .ToListAsync(ct))
            .OrderByDescending(f => f.ProbedAtUtc).Take(limit).ToList();
        return (count, failures);
    }

    /// <summary>Starts the backfill in the background. By default only unprobed files are picked
    /// up; retryFailed also re-probes recorded failures. False with a reason when ffprobe is
    /// missing or a backfill is already running.</summary>
    public async Task<(bool Started, string? Refusal)> TryStartBackfillAsync(bool retryFailed, CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_backfill.Running) return (false, "A probe backfill is already running.");
        }
        if (await _tools.FindToolPathAsync("ffprobe", ct) is null)
            return (false, "ffprobe was not found. Download ffmpeg or set its folder first, then run the backfill.");
        var cancel = new CancellationTokenSource();
        lock (_stateLock)
        {
            if (_backfill.Running)
            {
                cancel.Dispose();
                return (false, "A probe backfill is already running.");
            }
            _backfillCancel = cancel;
            _backfill = new ProbeBackfillState(true, 0, 0, 0, "Starting…", _time.GetUtcNow(), null);
        }
        _ = Task.Run(() => RunBackfillAsync(retryFailed, cancel.Token));
        return (true, null);
    }

    public void CancelBackfill()
    {
        lock (_stateLock) _backfillCancel?.Cancel();
    }

    /// <summary>The backfill itself, awaitable for tests. Picks only unprobed Present rows
    /// (plus recorded failures when retryFailed), in batches, until none remain.</summary>
    public async Task<ProbeBackfillState> RunBackfillAsync(bool retryFailed, CancellationToken ct)
    {
        var started = BackfillState.StartedUtc ?? _time.GetUtcNow();
        var historyId = await StartHistoryAsync(ct);
        var total = 0;
        var done = 0;
        var failed = 0;
        string message;
        var success = true;
        try
        {
            var ffprobe = await _tools.FindToolPathAsync("ffprobe", ct)
                ?? throw new InvalidOperationException("ffprobe was not found. Download ffmpeg or set its folder first.");
            await using (var db = await _db.CreateDbContextAsync(ct))
            {
                total = await BackfillQuery(db, retryFailed).CountAsync(ct);
            }
            SetBackfill(new ProbeBackfillState(true, total, 0, 0, null, started, null));
            // Probed rows drop out of the query on their own. Only rows probing skipped (deleted
            // or no longer Present mid-run) would be picked again, so those are remembered here.
            var skipped = new HashSet<int>();
            while (!ct.IsCancellationRequested)
            {
                List<int> batch;
                await using (var db = await _db.CreateDbContextAsync(ct))
                {
                    batch = await BackfillQuery(db, retryFailed)
                        .Where(f => !skipped.Contains(f.Id))
                        .OrderBy(f => f.Id).Take(BatchSize).Select(f => f.Id).ToListAsync(ct);
                }
                if (batch.Count == 0) break;
                using var gate = new SemaphoreSlim(Concurrency);
                await Task.WhenAll(batch.Select(async id =>
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        if (await ProbeOneAsync(id, ffprobe, ct))
                        {
                            Interlocked.Increment(ref done);
                            SetBackfill(BackfillState with { Done = done, Failed = failed });
                        }
                    }
                    finally { gate.Release(); }
                }));
                await using var recount = await _db.CreateDbContextAsync(CancellationToken.None);
                failed += await recount.MediaFiles.CountAsync(
                    f => batch.Contains(f.Id) && f.ProbeError != null, CancellationToken.None);
                foreach (var id in await BackfillQuery(recount, retryFailed)
                             .Where(f => batch.Contains(f.Id)).Select(f => f.Id).ToListAsync(CancellationToken.None))
                    skipped.Add(id);
                SetBackfill(BackfillState with { Done = done, Failed = failed });
            }
            message = ct.IsCancellationRequested
                ? $"Probe backfill cancelled after {done} of {total} file(s); run it again to continue."
                : $"Probed {done} file(s)" + (failed > 0 ? $", {failed} failed (see probe failures)." : ".");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            message = $"Probe backfill cancelled after {done} of {total} file(s); run it again to continue.";
        }
        catch (Exception ex)
        {
            success = false;
            message = ex.Message;
            _log.LogWarning(ex, "Probe backfill failed");
        }
        var finished = new ProbeBackfillState(false, total, done, failed, message, started, _time.GetUtcNow());
        SetBackfill(finished);
        await FinishHistoryAsync(historyId, success, message);
        lock (_stateLock)
        {
            _backfillCancel?.Dispose();
            _backfillCancel = null;
        }
        return finished;
    }

    private static IQueryable<MediaFile> BackfillQuery(OneArrDbContext db, bool retryFailed) =>
        db.MediaFiles.Where(f => f.Status == MediaFileStatus.Present &&
            (f.ProbedAtUtc == null || (retryFailed && f.ProbeError != null)));

    private async Task<int> StartHistoryAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await _db.CreateDbContextAsync(ct);
            var history = new JobHistory { Name = "probe-backfill", StartedAt = _time.GetUtcNow() };
            db.JobHistories.Add(history);
            await db.SaveChangesAsync(ct);
            return history.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not record probe backfill in job history");
            return 0;
        }
    }

    private async Task FinishHistoryAsync(int historyId, bool success, string message)
    {
        if (historyId == 0) return;
        try
        {
            await using var db = await _db.CreateDbContextAsync(CancellationToken.None);
            var row = await db.JobHistories.FirstOrDefaultAsync(h => h.Id == historyId, CancellationToken.None);
            if (row is null) return;
            row.FinishedAt = _time.GetUtcNow();
            row.Success = success;
            row.Message = Truncate(message, 1000);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not finish probe backfill job history");
        }
    }

    private static string? FirstLine(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return line is null ? null : Truncate(line, 500);
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
