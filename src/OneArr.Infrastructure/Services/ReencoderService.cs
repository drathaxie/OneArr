using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OneArr.Application;
using OneArr.Domain;
using OneArr.Infrastructure.Files;
using OneArr.Infrastructure.Library;
using OneArr.Infrastructure.Media;
using OneArr.Infrastructure.Persistence;

namespace OneArr.Infrastructure.Services;

// DTOs for the Re-encoder page. Property names serialize camelCase like the rest of the API.

/// <summary>The single global re-encode rule. Stored as JSON in settings; snapshotted onto each
/// job at enqueue time. Quality is CRF (software) / constant-quality (hardware): lower is
/// better and bigger; 18–24 is sane for library re-encodes, 20 the default.</summary>
public sealed record ReencodeRuleDto(
    string MediaTypes, double MinSizeGb, string SourceCodecs, bool IncludeRemux,
    string TargetCodec, int Quality, string EncoderPreference, int MaxHeight,
    int MinSavingsPercent, bool SkipHdr, double MinBitrateMbps, int Concurrency,
    int? ScheduleStartHour, int? ScheduleEndHour)
{
    public static ReencodeRuleDto Default => new(
        MediaTypes: "all", MinSizeGb: 8, SourceCodecs: "h264,vc1,mpeg2video,mpeg4",
        IncludeRemux: true, TargetCodec: "hevc", Quality: 20, EncoderPreference: "auto",
        MaxHeight: 0, MinSavingsPercent: 15, SkipHdr: true, MinBitrateMbps: 0,
        Concurrency: 1, ScheduleStartHour: null, ScheduleEndHour: null);
}

public sealed record EncoderStatusDto(
    string Name, string Codec, string Kind, bool Hardware, string Label, bool Listed,
    bool Tested, bool? Usable, string? TestMessage, double? TestSpeed, DateTimeOffset? TestedUtc);

public sealed record EncodersDto(
    bool FfmpegFound, string? Problem, IReadOnlyList<string> Hwaccels,
    IReadOnlyList<EncoderStatusDto> Encoders, string? AutoHevcEncoder, string? AutoAv1Encoder);

public sealed record ReencodePreviewFileDto(
    int MediaFileId, string Path, string Title, string MediaType, long SizeBytes,
    string? VideoCodec, int? VideoWidth, int? VideoHeight, long? BitrateBps,
    double? DurationSeconds, string? Source,
    long EstimatedOutputBytes, long EstimatedSavingsBytes, string? BlockedReason);

public sealed record ReencodePreviewDto(
    IReadOnlyList<ReencodePreviewFileDto> Files,
    long TotalSizeBytes, long TotalEstimatedOutputBytes, long TotalEstimatedSavingsBytes,
    int UnprobedCount, int ProbeFailedCount,
    IReadOnlyDictionary<string, int> ExcludedCounts,
    SeedingCheckDto Seeding, string? ResolvedEncoder, string? EncoderProblem);

public sealed record ReencodeSelection(int MediaFileId, string Path, long SizeBytes);
public sealed record ReencodeSkipDto(int MediaFileId, string Message);
public sealed record ReencodeEnqueueResultDto(
    IReadOnlyList<int> JobIds, IReadOnlyList<ReencodeSkipDto> Skipped, string Message);

public sealed record ReencodeJobDto(
    int Id, int MediaFileId, string Status, string SourcePath, long SourceSizeBytes,
    string TargetCodec, int Quality, string Encoder, int MaxHeight, int MinSavingsPercent,
    double ProgressPercent, long? EtaSeconds, string? OutputPath, long? OutputSizeBytes,
    string? QuarantinePath, int Attempts, string? Message, string? LogTail,
    DateTimeOffset CreatedUtc, DateTimeOffset? StartedUtc, DateTimeOffset? FinishedUtc);

public sealed record ReencoderStatusDto(
    ReencodeRuleDto Rule, bool QueuePaused, bool InScheduleWindow, int RunningCount,
    EncodersDto Encoders, IReadOnlyList<ReencodeJobDto> Jobs);

/// <summary>
/// Re-encoder: rule-based preview -&gt; explicit confirm -&gt; persistent queue -&gt; verified swap.
///
/// Safety, in order: preview only reads probe data and enqueues nothing; enqueue revalidates
/// against the preview (path+size, still matching, not seeding, quarantine usable, encoder
/// resolvable) so a stale preview cannot queue the wrong file; each job re-checks seeding,
/// quarantine and file identity immediately before encoding (fail closed, before any encode
/// work when quarantine is unavailable); the encode writes a temp file beside the source (same
/// volume); the output is ffprobe-verified (duration, codec/dimensions, audio/subtitle track
/// counts, at least the minimum savings) and discarded with the original untouched when it
/// fails; only then does the original move to quarantine (the same QuarantinedFile mechanism
/// as duplicate removal, retention purge included) and the replacement rename into place.
/// The original is never deleted by this path. HDR sources are skipped by default because
/// tone mapping / metadata handling varies by encoder; the operator can opt in explicitly.
/// </summary>
public sealed class ReencoderService
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TestEncodeTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan EncodersCacheFor = TimeSpan.FromSeconds(60);

    private readonly IDbContextFactory<OneArrDbContext> _db;
    private readonly SettingsStore _settings;
    private readonly FfmpegToolsService _tools;
    private readonly IProcessRunner _runner;
    private readonly SeedingCheck _seeding;
    private readonly TimeProvider _time;
    private readonly ILogger<ReencoderService> _log;

    private readonly object _stateLock = new();
    private (DateTimeOffset At, EncodersDto Status)? _encodersCache;
    private bool _recovered;

    /// <summary>One encode running in this process. Intent records why its token was cancelled
    /// (pause/cancel) so the settle step can tell operator actions from host shutdown, which
    /// returns the job to Queued instead.</summary>
    private sealed class RunningEntry
    {
        public required int MediaFileId { get; init; }
        public CancellationTokenSource Cancel { get; } = new();
        public string Intent = "none";
    }
    private readonly Dictionary<int, RunningEntry> _running = new();

    public ReencoderService(IDbContextFactory<OneArrDbContext> db, SettingsStore settings,
        FfmpegToolsService tools, IProcessRunner runner, IDownloadClient client,
        TimeProvider time, ILogger<ReencoderService> log)
    {
        _db = db;
        _settings = settings;
        _tools = tools;
        _runner = runner;
        _seeding = new SeedingCheck(db, settings, client, log);
        _time = time;
        _log = log;
    }

    // ---------- rule ----------

    public async Task<ReencodeRuleDto> GetRuleAsync(CancellationToken ct = default)
    {
        var raw = await _settings.GetAsync(SettingKeys.ReencoderRule, ct);
        if (string.IsNullOrWhiteSpace(raw)) return ReencodeRuleDto.Default;
        try
        {
            var rule = JsonSerializer.Deserialize<ReencodeRuleDto>(raw, Json);
            return rule is null ? ReencodeRuleDto.Default : ValidateRule(rule);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            _log.LogWarning("Stored re-encoder rule is invalid ({Message}); using defaults", ex.Message);
            return ReencodeRuleDto.Default;
        }
    }

    public async Task<ReencodeRuleDto> SaveRuleAsync(ReencodeRuleDto rule, CancellationToken ct = default)
    {
        var valid = ValidateRule(rule);
        await _settings.SetAsync(SettingKeys.ReencoderRule, JsonSerializer.Serialize(valid, Json), ct);
        return valid;
    }

    /// <summary>Normalizes and bounds-checks a rule. Throws ArgumentException with a plain
    /// message the UI can show; never silently clamps an operator's number into another rule.</summary>
    public static ReencodeRuleDto ValidateRule(ReencodeRuleDto rule)
    {
        var mediaTypes = (rule.MediaTypes ?? "").Trim().ToLowerInvariant();
        if (mediaTypes is not ("all" or "movie" or "series"))
            throw new ArgumentException("Media types must be all, movie or series");
        if (rule.MinSizeGb is < 0 or > 500)
            throw new ArgumentException("Minimum file size must be between 0 and 500 GB");
        var codecs = (rule.SourceCodecs ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToLowerInvariant()).Distinct().ToList();
        if (codecs.Count == 0 && !rule.IncludeRemux)
            throw new ArgumentException("Pick at least one source codec, or include remuxes");
        var target = (rule.TargetCodec ?? "").Trim().ToLowerInvariant();
        if (target is not ("hevc" or "av1"))
            throw new ArgumentException("Target codec must be hevc or av1");
        if (rule.Quality is < 10 or > 40)
            throw new ArgumentException("Quality (CRF/CQ) must be between 10 and 40; 18–24 is the sane range");
        var preference = (rule.EncoderPreference ?? "auto").Trim().ToLowerInvariant();
        if (preference != "auto")
        {
            var known = EncoderProbe.Find(preference);
            if (known is null || known.Kind != "video")
                throw new ArgumentException($"Unknown encoder preference: {rule.EncoderPreference}");
            if (known.Codec != target)
                throw new ArgumentException($"{known.Name} encodes {known.Codec}, not {target}");
        }
        if (rule.MaxHeight is not (0 or 480 or 720 or 1080 or 1440 or 2160))
            throw new ArgumentException("Max height must be 0 (keep resolution), 480, 720, 1080, 1440 or 2160");
        if (rule.MinSavingsPercent is < 0 or > 90)
            throw new ArgumentException("Minimum savings must be between 0 and 90 percent");
        if (rule.MinBitrateMbps is < 0 or > 200)
            throw new ArgumentException("Minimum bitrate floor must be between 0 and 200 Mbps");
        if (rule.Concurrency is < 1 or > 2)
            throw new ArgumentException("Concurrency must be 1 or 2");
        foreach (var hour in new[] { rule.ScheduleStartHour, rule.ScheduleEndHour })
            if (hour is < 0 or > 23)
                throw new ArgumentException("Schedule hours must be between 0 and 23");
        if ((rule.ScheduleStartHour is null) != (rule.ScheduleEndHour is null))
            throw new ArgumentException("Set both schedule hours, or neither for no window");
        if (rule.ScheduleStartHour is int s && rule.ScheduleEndHour is int e && s == e)
            throw new ArgumentException("Schedule start and end hours must differ (use no window for all day)");
        return rule with
        {
            MediaTypes = mediaTypes,
            SourceCodecs = string.Join(",", codecs),
            TargetCodec = target,
            EncoderPreference = preference,
        };
    }

    /// <summary>Whether new encodes may start at this local hour. No window means always.
    /// Windows may wrap past midnight (22–6). A running encode finishing outside the window
    /// is fine; only starts are gated.</summary>
    public static bool InScheduleWindow(int localHour, int? startHour, int? endHour)
    {
        if (startHour is not int start || endHour is not int end) return true;
        return start < end
            ? localHour >= start && localHour < end
            : localHour >= start || localHour < end;
    }

    // ---------- encoder capability ----------

    public sealed record EncoderTestResult(bool Usable, string Message, double? Speed, DateTimeOffset TestedUtc);

    private async Task<Dictionary<string, EncoderTestResult>> LoadEncoderTestsAsync(CancellationToken ct)
    {
        var raw = await _settings.GetAsync(SettingKeys.ReencoderEncoderTests, ct);
        if (string.IsNullOrWhiteSpace(raw)) return new();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, EncoderTestResult>>(raw, Json) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    /// <summary>Detected encoders: what `ffmpeg -encoders` lists, merged with persisted
    /// test-encode verdicts. Listed is not usable — a hardware encoder that failed its test
    /// (or has not been tested) is reported as such, and auto preference only trusts tested
    /// hardware, falling back to listed software.</summary>
    public async Task<EncodersDto> GetEncodersAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (_encodersCache is { } cached && _time.GetUtcNow() - cached.At < EncodersCacheFor)
                return cached.Status;
        }
        var ffmpeg = await _tools.FindToolPathAsync("ffmpeg", ct);
        if (ffmpeg is null)
        {
            var missing = new EncodersDto(false,
                "ffmpeg was not found. Download it or set its folder in Settings → Media Probing first.",
                [], EncoderProbe.Known.Select(k => new EncoderStatusDto(
                    k.Name, k.Codec, k.Kind, k.Hardware, k.Label, false, false, null, null, null, null)).ToList(),
                null, null);
            lock (_stateLock) _encodersCache = (_time.GetUtcNow(), missing);
            return missing;
        }
        var encodersRun = await _runner.RunAsync(ffmpeg, ["-hide_banner", "-encoders"], ToolTimeout, ct);
        var listed = encodersRun.Success ? EncoderProbe.ParseEncoders(encodersRun.StdOut) : new HashSet<string>();
        var hwRun = await _runner.RunAsync(ffmpeg, ["-hide_banner", "-hwaccels"], ToolTimeout, ct);
        var hwaccels = hwRun.Success ? EncoderProbe.ParseHwaccels(hwRun.StdOut) : [];
        var tests = await LoadEncoderTestsAsync(ct);

        var statuses = EncoderProbe.Known.Select(k =>
        {
            var isListed = k.Name == "copy" || listed.Contains(k.Name);
            tests.TryGetValue(k.Name, out var test);
            // Copy is built into ffmpeg itself; there is nothing to test.
            bool? usable = k.Name == "copy" ? true : test?.Usable;
            return new EncoderStatusDto(k.Name, k.Codec, k.Kind, k.Hardware, k.Label, isListed,
                Tested: test is not null, Usable: usable,
                TestMessage: test?.Message, TestSpeed: test?.Speed, TestedUtc: test?.TestedUtc);
        }).ToList();

        var status = new EncodersDto(true,
            encodersRun.Success ? null : "ffmpeg -encoders failed; encoder detection is unavailable.",
            hwaccels, statuses,
            ResolveAutoEncoder(statuses, "hevc"), ResolveAutoEncoder(statuses, "av1"));
        lock (_stateLock) _encodersCache = (_time.GetUtcNow(), status);
        return status;
    }

    /// <summary>Auto preference: first tested-usable hardware encoder for the codec, else the
    /// listed software encoder unless its test failed. Untested hardware is never assumed.</summary>
    public static string? ResolveAutoEncoder(IReadOnlyList<EncoderStatusDto> encoders, string targetCodec)
    {
        var candidates = encoders.Where(e => e.Kind == "video" && e.Codec == targetCodec && e.Listed).ToList();
        var hardware = candidates.FirstOrDefault(e => e.Hardware && e.Usable == true);
        if (hardware is not null) return hardware.Name;
        var software = candidates.FirstOrDefault(e => !e.Hardware && e.Usable != false);
        return software?.Name;
    }

    /// <summary>The encoder a rule would use, or a plain problem when none can. An explicit
    /// preference must be listed and not test-failed; untested explicit hardware is allowed
    /// (the operator chose it) but the job log will show the failure if it cannot run.</summary>
    public static (string? Encoder, string? Problem) ResolveEncoder(EncodersDto encoders, ReencodeRuleDto rule)
    {
        if (!encoders.FfmpegFound) return (null, encoders.Problem);
        if (rule.EncoderPreference == "auto")
        {
            var auto = rule.TargetCodec == "av1" ? encoders.AutoAv1Encoder : encoders.AutoHevcEncoder;
            return auto is not null
                ? (auto, null)
                : (null, $"No usable {rule.TargetCodec} encoder: no tested hardware encoder and no listed software encoder. Run a test encode, or install an ffmpeg build with libx265/libsvtav1.");
        }
        var chosen = encoders.Encoders.FirstOrDefault(e => e.Name == rule.EncoderPreference);
        if (chosen is null || !chosen.Listed)
            return (null, $"{rule.EncoderPreference} is not listed by this ffmpeg build");
        if (chosen.Usable == false)
            return (null, $"{rule.EncoderPreference} failed its test encode ({chosen.TestMessage}) and is not usable on this machine");
        return (chosen.Name, null);
    }

    /// <summary>Runs the tiny synthetic test encode for one encoder and persists the verdict.
    /// Success requires exit 0 and a non-empty output file; speed comes from ffmpeg's own
    /// figure when reported, else synthetic seconds over wall time.</summary>
    public async Task<EncoderStatusDto> TestEncoderAsync(string name, CancellationToken ct = default)
    {
        var known = EncoderProbe.Find(name)
            ?? throw new ArgumentException($"Unknown encoder: {name}");
        if (known.Name == "copy")
            throw new ArgumentException("Stream copy is built into ffmpeg; there is nothing to test");
        var ffmpeg = await _tools.FindToolPathAsync("ffmpeg", ct)
            ?? throw new ArgumentException("ffmpeg was not found. Download it or set its folder in Settings → Media Probing first.");
        var encoders = await GetEncodersAsync(ct);
        if (!encoders.Encoders.First(e => e.Name == known.Name).Listed)
            throw new ArgumentException($"{known.Name} is not listed by this ffmpeg build");

        var temp = Path.Combine(Path.GetTempPath(), "onearr-encoder-test-" + Guid.NewGuid().ToString("N") + ".mkv");
        var started = _time.GetUtcNow();
        EncoderTestResult result;
        try
        {
            var run = await _runner.RunAsync(ffmpeg, EncoderProbe.TestEncodeArgs(known, temp), TestEncodeTimeout, ct);
            var elapsed = Math.Max(0.001, (_time.GetUtcNow() - started).TotalSeconds);
            var produced = File.Exists(temp) && new FileInfo(temp).Length > 0;
            if (run.Success && produced)
            {
                var speed = EncoderProbe.ParseSpeed(run.StdErr) ?? EncoderProbe.TestEncodeSeconds / elapsed;
                result = new EncoderTestResult(true,
                    $"Test encode succeeded at {speed:0.0}x realtime", Math.Round(speed, 2), _time.GetUtcNow());
            }
            else
            {
                var detail = run.TimedOut ? "test encode timed out"
                    : LastMeaningfulLine(run.StdErr) ?? $"ffmpeg exited with code {run.ExitCode}";
                result = new EncoderTestResult(false,
                    $"Not usable on this machine: {detail}", null, _time.GetUtcNow());
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { /* temp */ }
        }

        var tests = await LoadEncoderTestsAsync(ct);
        tests[known.Name] = result;
        await _settings.SetAsync(SettingKeys.ReencoderEncoderTests, JsonSerializer.Serialize(tests, Json), ct);
        lock (_stateLock) _encodersCache = null;
        var refreshed = await GetEncodersAsync(ct);
        return refreshed.Encoders.First(e => e.Name == known.Name);
    }

    private static string? LastMeaningfulLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) is { } line
            ? (line.Length <= 300 ? line : line[..300])
            : null;

    // ---------- matching and estimates (pure) ----------

    /// <summary>Bitrate above which a file already in the target codec is still worth
    /// re-encoding (a remux-grade stream in an efficient codec). Below it, re-encoding the
    /// same codec only loses quality.</summary>
    public static long SaneBitrateCeilingBps(string targetCodec, int? height)
    {
        var mbps = height switch
        {
            >= 1600 => 40.0,
            >= 900 => 14.0,
            >= 600 => 7.0,
            _ => 4.0,
        };
        if (targetCodec == "av1") mbps *= 0.75;
        return (long)(mbps * 1_000_000);
    }

    /// <summary>Effective bitrate: probed when present, else size over duration.</summary>
    public static long? EffectiveBitrateBps(MediaFile file)
    {
        if (file.BitrateBps is long bps && bps > 0) return bps;
        if (file.DurationSeconds is double duration && duration > 0)
            return (long)(file.SizeBytes * 8.0 / duration);
        return null;
    }

    /// <summary>
    /// Whether a probed file matches the rule, and if not, the exclusion bucket for the preview
    /// summary. Pure: seeding/quarantine/queue state are layered on by the preview as blocked
    /// reasons, because those change without the file changing.
    /// </summary>
    public static (bool Matches, string? ExcludedReason) Evaluate(MediaFile file, string? mediaType, ReencodeRuleDto rule)
    {
        if (mediaType is null) return (false, "not linked to a movie or episode");
        if (rule.MediaTypes != "all" && rule.MediaTypes != mediaType)
            return (false, "other media type");
        if (file.SizeBytes < rule.MinSizeGb * 1024 * 1024 * 1024)
            return (false, "below minimum size");
        var bitrate = EffectiveBitrateBps(file);
        if (rule.MinBitrateMbps > 0 && (bitrate is null || bitrate < rule.MinBitrateMbps * 1_000_000))
            return (false, "below bitrate floor");
        if (rule.SkipHdr && file.ColorTransfer is "smpte2084" or "arib-std-b67")
            return (false, "HDR (skip-HDR is on)");
        var codec = file.VideoCodec?.ToLowerInvariant();
        if (string.IsNullOrEmpty(codec)) return (false, "no video codec probed");
        var isRemux = string.Equals(file.Source, "remux", StringComparison.OrdinalIgnoreCase);
        var codecListed = rule.SourceCodecs.Split(',').Contains(codec);
        if (codec == rule.TargetCodec)
        {
            var ceiling = SaneBitrateCeilingBps(rule.TargetCodec, file.VideoHeight ?? file.Resolution);
            if (bitrate is null || bitrate <= ceiling)
                return (false, $"already {rule.TargetCodec} at a sane bitrate");
            // Over the ceiling it is eligible only when the operator targeted it somehow:
            // listed as a source codec, or a remux with remuxes included.
            if (!codecListed && !(isRemux && rule.IncludeRemux))
                return (false, $"already {rule.TargetCodec}");
            return (true, null);
        }
        if (codecListed) return (true, null);
        if (isRemux && rule.IncludeRemux) return (true, null);
        return (false, "source codec not targeted");
    }

    /// <summary>
    /// Honest size estimate from a bits-per-pixel model, labelled an estimate everywhere it is
    /// shown: video bitrate = width × height × 24fps × bpp, where bpp at quality 20 is 0.085
    /// for HEVC and 0.060 for AV1 and halves/doubles every 6 quality points (the usual CRF
    /// rule of thumb). Audio/subtitles are copied, so they are allowed at 128 kbps per audio
    /// channel from the probe (640 kbps when channels are unknown) plus 1% container overhead.
    /// Real results vary with content; the minimum-savings verification is the real guard.
    /// </summary>
    public static long EstimateOutputBytes(MediaFile file, ReencodeRuleDto rule)
    {
        var width = file.VideoWidth ?? 1920;
        var height = file.VideoHeight ?? file.Resolution ?? 1080;
        if (rule.MaxHeight > 0 && height > rule.MaxHeight)
        {
            width = (int)Math.Round(width * (double)rule.MaxHeight / height / 2) * 2;
            height = rule.MaxHeight;
        }
        var baseBpp = rule.TargetCodec == "av1" ? 0.060 : 0.085;
        var bpp = baseBpp * Math.Pow(2, (20 - rule.Quality) / 6.0);
        var videoBps = width * (double)height * 24 * bpp;
        var audioBps = AudioAllowanceBps(file);
        var duration = file.DurationSeconds ?? 0;
        if (duration <= 0) return file.SizeBytes;
        var estimate = (videoBps + audioBps) * duration / 8 * 1.01;
        return Math.Max(1, (long)estimate);
    }

    private static double AudioAllowanceBps(MediaFile file)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(file.AudioTracksJson))
            {
                var tracks = JsonSerializer.Deserialize<List<AudioTrackInfo>>(file.AudioTracksJson, Json) ?? [];
                if (tracks.Count > 0)
                    return tracks.Sum(t => (t.Channels ?? 6) * 128_000.0);
            }
        }
        catch (JsonException) { /* fall through to the default allowance */ }
        return 640_000;
    }

    // ---------- preview ----------

    private sealed record Candidate(MediaFile File, string Title, string? MediaType);

    private async Task<List<Candidate>> LoadCandidatesAsync(CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var rows = await db.MediaFiles.AsNoTracking().Include(f => f.EpisodeLinks)
            .Where(f => f.Status == MediaFileStatus.Present).ToListAsync(ct);
        var itemIds = rows.Where(r => r.MediaItemId is not null).Select(r => r.MediaItemId!.Value).ToHashSet();
        var episodeIds = rows.SelectMany(r => r.EpisodeLinks.Select(l => l.EpisodeId)).ToHashSet();
        var episodes = episodeIds.Count == 0
            ? new Dictionary<int, Episode>()
            : await db.Episodes.AsNoTracking().Where(e => episodeIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        foreach (var ep in episodes.Values) itemIds.Add(ep.MediaItemId);
        var items = itemIds.Count == 0
            ? new Dictionary<int, MediaItem>()
            : await db.MediaItems.AsNoTracking().Where(m => itemIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);

        return rows.Select(row =>
        {
            string? mediaType = null;
            var title = Path.GetFileName(row.Path);
            if (row.EpisodeLinks.Count > 0)
            {
                mediaType = "series";
                var ep = episodes.GetValueOrDefault(row.EpisodeLinks[0].EpisodeId);
                if (ep is not null && items.TryGetValue(ep.MediaItemId, out var series))
                    title = $"{series.Title} S{ep.SeasonNumber:00}E{ep.EpisodeNumber:00}" +
                            (row.EpisodeLinks.Count > 1 ? $" (+{row.EpisodeLinks.Count - 1} more)" : "");
            }
            else if (row.MediaItemId is int id && items.TryGetValue(id, out var item))
            {
                mediaType = item.MediaType == MediaType.Movie ? "movie" : "series";
                title = item.Year is int year ? $"{item.Title} ({year})" : item.Title;
            }
            return new Candidate(row, title, mediaType);
        }).ToList();
    }

    /// <summary>Preview only: reads probe data, enqueues nothing, touches no files. Unprobed
    /// and probe-failed files are excluded and counted so the operator knows to backfill.
    /// Matching files that cannot run right now (seeding, quarantine unusable, already queued)
    /// are shown with their blocked reason instead of silently vanishing.</summary>
    public async Task<ReencodePreviewDto> PreviewAsync(ReencodeRuleDto? ruleOverride = null, CancellationToken ct = default)
    {
        var rule = ruleOverride is null ? await GetRuleAsync(ct) : ValidateRule(ruleOverride);
        var candidates = await LoadCandidatesAsync(ct);
        var unprobed = candidates.Count(c => c.File.ProbedAtUtc is null);
        var probeFailed = candidates.Count(c => c.File.ProbeError is not null);

        var excluded = new Dictionary<string, int>();
        var matching = new List<Candidate>();
        foreach (var candidate in candidates)
        {
            if (candidate.File.ProbedAtUtc is null || candidate.File.ProbeError is not null) continue;
            var (matches, reason) = Evaluate(candidate.File, candidate.MediaType, rule);
            if (matches) matching.Add(candidate);
            else if (reason is not null) excluded[reason] = excluded.GetValueOrDefault(reason) + 1;
        }

        var (seedingBlocked, seedingReport) = await _seeding.CheckAsync(
            matching.Select(c => (c.File.Id, c.File.Path)).ToList(), ct);
        var recycleBin = await _settings.GetAsync(SettingKeys.RecycleBin, ct);
        HashSet<int> activeJobFiles;
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            activeJobFiles = (await db.ReencodeJobs.AsNoTracking()
                .Where(j => j.Status == ReencodeJobStatus.Queued
                            || j.Status == ReencodeJobStatus.Running
                            || j.Status == ReencodeJobStatus.Paused)
                .Select(j => j.MediaFileId).ToListAsync(ct)).ToHashSet();
        }

        var files = matching
            .OrderByDescending(c => c.File.SizeBytes)
            .Select(c =>
            {
                string? blocked = null;
                if (seedingBlocked.TryGetValue(c.File.Id, out var seedingReason)) blocked = seedingReason;
                else if (activeJobFiles.Contains(c.File.Id)) blocked = "Already in the re-encode queue";
                else if (RecycleBin.Problem(recycleBin, c.File.Path) is string problem)
                    blocked = problem + ". Originals are quarantined there, never deleted";
                var estimate = EstimateOutputBytes(c.File, rule);
                return new ReencodePreviewFileDto(
                    c.File.Id, c.File.Path, c.Title, c.MediaType!, c.File.SizeBytes,
                    c.File.VideoCodec, c.File.VideoWidth, c.File.VideoHeight,
                    EffectiveBitrateBps(c.File), c.File.DurationSeconds, c.File.Source,
                    estimate, c.File.SizeBytes - estimate, blocked);
            }).ToList();

        var encoders = await GetEncodersAsync(ct);
        var (encoder, encoderProblem) = ResolveEncoder(encoders, rule);
        var selectable = files.Where(f => f.BlockedReason is null).ToList();
        return new ReencodePreviewDto(
            files,
            selectable.Sum(f => f.SizeBytes),
            selectable.Sum(f => f.EstimatedOutputBytes),
            selectable.Sum(f => f.EstimatedSavingsBytes),
            unprobed, probeFailed, excluded, seedingReport, encoder, encoderProblem);
    }

    // ---------- enqueue and queue operations ----------

    /// <summary>Confirm step: revalidates every selection against a fresh preview of the same
    /// rule (path+size unchanged, still matching, not blocked), saves the rule as current, and
    /// creates Queued job rows with the rule snapshotted. Selections that no longer validate
    /// are skipped and reported, never queued on the preview's say-so.</summary>
    public async Task<ReencodeEnqueueResultDto> EnqueueAsync(
        ReencodeRuleDto ruleInput, IReadOnlyList<ReencodeSelection> selections, CancellationToken ct = default)
    {
        var rule = ValidateRule(ruleInput);
        if (selections.Count == 0) throw new ArgumentException("No files were selected");
        if (selections.Select(s => s.MediaFileId).Distinct().Count() != selections.Count)
            throw new ArgumentException("The same file was selected twice");

        var preview = await PreviewAsync(rule, ct);
        if (preview.ResolvedEncoder is null)
            throw new ArgumentException(preview.EncoderProblem ?? "No usable encoder for this rule");
        var byId = preview.Files.ToDictionary(f => f.MediaFileId);
        var skipped = new List<ReencodeSkipDto>();
        var now = _time.GetUtcNow();
        var jobIds = new List<int>();

        await using var db = await _db.CreateDbContextAsync(ct);
        foreach (var selection in selections)
        {
            if (!byId.TryGetValue(selection.MediaFileId, out var file))
            {
                skipped.Add(new(selection.MediaFileId, "Skipped: no longer matches the rule (changed since preview)"));
                continue;
            }
            if (!string.Equals(file.Path, selection.Path, StringComparison.Ordinal)
                || file.SizeBytes != selection.SizeBytes)
            {
                skipped.Add(new(selection.MediaFileId, "Skipped: path or size changed since preview"));
                continue;
            }
            if (file.BlockedReason is not null)
            {
                skipped.Add(new(selection.MediaFileId, "Skipped: " + file.BlockedReason));
                continue;
            }
            var job = new ReencodeJob
            {
                MediaFileId = file.MediaFileId,
                Status = ReencodeJobStatus.Queued,
                SourcePath = file.Path,
                SourceSizeBytes = file.SizeBytes,
                TargetCodec = rule.TargetCodec,
                Quality = rule.Quality,
                Encoder = preview.ResolvedEncoder!,
                MaxHeight = rule.MaxHeight,
                MinSavingsPercent = rule.MinSavingsPercent,
                SkipHdr = rule.SkipHdr,
                CreatedUtc = now,
            };
            db.ReencodeJobs.Add(job);
            await db.SaveChangesAsync(ct);
            jobIds.Add(job.Id);
        }
        if (jobIds.Count > 0) await SaveRuleAsync(rule, ct);
        return new ReencodeEnqueueResultDto(jobIds, skipped,
            jobIds.Count == 0
                ? "Nothing was queued — every selection was skipped (see reasons)."
                : $"Queued {jobIds.Count} encode(s) with {preview.ResolvedEncoder}" +
                  (skipped.Count > 0 ? $"; {skipped.Count} skipped." : "."));
    }

    public async Task<bool> GetQueuePausedAsync(CancellationToken ct = default) =>
        await _settings.GetBoolAsync(SettingKeys.ReencoderQueuePaused, false, ct);

    public async Task<bool> SetQueuePausedAsync(bool paused, CancellationToken ct = default)
    {
        await _settings.SetAsync(SettingKeys.ReencoderQueuePaused, paused.ToString(), ct);
        return paused;
    }

    public async Task<ReencoderStatusDto> GetStatusAsync(CancellationToken ct = default)
    {
        var rule = await GetRuleAsync(ct);
        await using var db = await _db.CreateDbContextAsync(ct);
        var jobs = (await db.ReencodeJobs.AsNoTracking()
                .OrderByDescending(j => j.Id).Take(100).ToListAsync(ct))
            .Select(ToDto).ToList();
        int running;
        lock (_stateLock) running = _running.Count;
        return new ReencoderStatusDto(rule, await GetQueuePausedAsync(ct),
            InScheduleWindow(_time.GetLocalNow().Hour, rule.ScheduleStartHour, rule.ScheduleEndHour),
            running, await GetEncodersAsync(ct), jobs);
    }

    private static ReencodeJobDto ToDto(ReencodeJob j) => new(
        j.Id, j.MediaFileId, j.Status.ToString(), j.SourcePath, j.SourceSizeBytes,
        j.TargetCodec, j.Quality, j.Encoder, j.MaxHeight, j.MinSavingsPercent,
        Math.Round(j.ProgressPercent, 1), j.EtaSeconds, j.OutputPath, j.OutputSizeBytes,
        j.QuarantinePath, j.Attempts, j.Message, j.LogTail,
        j.CreatedUtc, j.StartedUtc, j.FinishedUtc);

    private async Task<ReencodeJob> LoadJobAsync(OneArrDbContext db, int jobId, CancellationToken ct) =>
        await db.ReencodeJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct)
        ?? throw new ArgumentException("That re-encode job no longer exists");

    /// <summary>Pause one job. Queued pauses immediately; running stops the encode and discards
    /// the temp output (resume re-encodes from the start — stated in the UI).</summary>
    public async Task<ReencodeJobDto> PauseJobAsync(int jobId, CancellationToken ct = default)
    {
        bool running;
        lock (_stateLock) running = _running.ContainsKey(jobId);
        lock (_stateLock)
        {
            if (_running.TryGetValue(jobId, out var entry))
            {
                entry.Intent = "pause";
                entry.Cancel.Cancel();
            }
        }
        await using var db = await _db.CreateDbContextAsync(ct);
        var job = await LoadJobAsync(db, jobId, ct);
        if (running) return ToDto(job); // worker settles it to Paused; UI polls status
        if (job.Status != ReencodeJobStatus.Queued)
            throw new ArgumentException($"Only a queued or running job can be paused (this one is {job.Status})");
        job.Status = ReencodeJobStatus.Paused;
        job.Message = "Paused before starting";
        await db.SaveChangesAsync(ct);
        return ToDto(job);
    }

    public async Task<ReencodeJobDto> ResumeJobAsync(int jobId, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var job = await LoadJobAsync(db, jobId, ct);
        if (job.Status != ReencodeJobStatus.Paused)
            throw new ArgumentException($"Only a paused job can be resumed (this one is {job.Status})");
        job.Status = ReencodeJobStatus.Queued;
        job.ProgressPercent = 0;
        job.EtaSeconds = null;
        job.Message = null;
        await db.SaveChangesAsync(ct);
        return ToDto(job);
    }

    /// <summary>Cancel one job. Running stops the encode and discards the temp output; the
    /// original is untouched in every case.</summary>
    public async Task<ReencodeJobDto> CancelJobAsync(int jobId, CancellationToken ct = default)
    {
        bool running;
        lock (_stateLock) running = _running.ContainsKey(jobId);
        lock (_stateLock)
        {
            if (_running.TryGetValue(jobId, out var entry))
            {
                entry.Intent = "cancel";
                entry.Cancel.Cancel();
            }
        }
        await using var db = await _db.CreateDbContextAsync(ct);
        var job = await LoadJobAsync(db, jobId, ct);
        if (running) return ToDto(job); // worker settles it to Cancelled; UI polls status
        if (job.Status is not (ReencodeJobStatus.Queued or ReencodeJobStatus.Paused))
            throw new ArgumentException($"Only a queued, paused or running job can be cancelled (this one is {job.Status})");
        job.Status = ReencodeJobStatus.Cancelled;
        job.FinishedUtc = _time.GetUtcNow();
        job.Message = "Cancelled before starting; original untouched";
        await db.SaveChangesAsync(ct);
        return ToDto(job);
    }

    /// <summary>Re-queue a finished job (failed/discarded/skipped/cancelled) with its original
    /// rule snapshot. Revalidation happens again at encode time.</summary>
    public async Task<ReencodeJobDto> RetryJobAsync(int jobId, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var job = await LoadJobAsync(db, jobId, ct);
        if (job.Status is not (ReencodeJobStatus.Failed or ReencodeJobStatus.DiscardedNotSmaller
                or ReencodeJobStatus.Skipped or ReencodeJobStatus.Cancelled))
            throw new ArgumentException($"Only a finished job can be retried (this one is {job.Status})");
        job.Status = ReencodeJobStatus.Queued;
        job.ProgressPercent = 0;
        job.EtaSeconds = null;
        job.Message = null;
        job.LogTail = null;
        job.FinishedUtc = null;
        await db.SaveChangesAsync(ct);
        return ToDto(job);
    }

    // ---------- worker ----------

    /// <summary>Restart recovery: a job left Running by a shutdown returns to Queued and its
    /// recorded temp output is removed, so the encode simply starts again. The original was
    /// never touched before the verified swap, so there is nothing else to repair.</summary>
    public async Task<int> RecoverOnStartupAsync(CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var stuck = await db.ReencodeJobs.Where(j => j.Status == ReencodeJobStatus.Running).ToListAsync(ct);
        foreach (var job in stuck)
        {
            if (!string.IsNullOrEmpty(job.TempPath))
            {
                try { if (File.Exists(job.TempPath)) File.Delete(job.TempPath); }
                catch (IOException ex)
                {
                    _log.LogWarning("Could not remove leftover encode temp {TempPath}: {Message}", job.TempPath, ex.Message);
                }
            }
            job.Status = ReencodeJobStatus.Queued;
            job.ProgressPercent = 0;
            job.EtaSeconds = null;
            job.TempPath = null;
            job.Message = "Recovered after restart; queued again";
        }
        if (stuck.Count > 0) await db.SaveChangesAsync(ct);
        lock (_stateLock) _recovered = true;
        return stuck.Count;
    }

    /// <summary>The queue loop, run by <see cref="ReencoderWorker"/> as its own hosted service:
    /// encodes can run for hours and must never block the minute-tick scheduler. Starts are
    /// gated by the queue pause and the schedule window; running encodes are not interrupted
    /// by either. Host shutdown cancels running encodes back to Queued.</summary>
    public async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        try { await RecoverOnStartupAsync(stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Re-encoder restart recovery failed; will retry on the next start");
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PumpAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "Re-encoder queue pass failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Starts encodes up to the rule's concurrency. Public so tests can drive one pass
    /// deterministically instead of running the loop.</summary>
    public async Task PumpAsync(CancellationToken ct)
    {
        bool recovered;
        lock (_stateLock) recovered = _recovered;
        if (!recovered) await RecoverOnStartupAsync(ct);
        var rule = await GetRuleAsync(ct);
        if (await GetQueuePausedAsync(ct)) return;
        if (!InScheduleWindow(_time.GetLocalNow().Hour, rule.ScheduleStartHour, rule.ScheduleEndHour)) return;
        while (true)
        {
            int running;
            lock (_stateLock) running = _running.Count;
            if (running >= rule.Concurrency) return;
            var jobId = await ClaimNextAsync(ct);
            if (jobId is null) return;
            _ = Task.Run(() => RunJobAsync(jobId.Value, ct), CancellationToken.None);
        }
    }

    /// <summary>Claims the oldest queued job whose file is not already encoding, marking it
    /// Running in the database and registering it for pause/cancel before any work starts.</summary>
    private async Task<int?> ClaimNextAsync(CancellationToken ct)
    {
        await using var db = await _db.CreateDbContextAsync(ct);
        var queued = (await db.ReencodeJobs.Where(j => j.Status == ReencodeJobStatus.Queued)
                .ToListAsync(ct))
            .OrderBy(j => j.CreatedUtc).ThenBy(j => j.Id).ToList();
        HashSet<int> busyFiles;
        lock (_stateLock) busyFiles = _running.Values.Select(e => e.MediaFileId).ToHashSet();
        foreach (var candidate in queued.Where(j => !busyFiles.Contains(j.MediaFileId)))
        {
            var claimed = await db.ReencodeJobs
                .Where(j => j.Id == candidate.Id && j.Status == ReencodeJobStatus.Queued)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(j => j.Status, ReencodeJobStatus.Running)
                    .SetProperty(j => j.StartedUtc, _time.GetUtcNow())
                    .SetProperty(j => j.FinishedUtc, (DateTimeOffset?)null)
                    .SetProperty(j => j.ProgressPercent, 0.0)
                    .SetProperty(j => j.EtaSeconds, (long?)null)
                    .SetProperty(j => j.Attempts, j => j.Attempts + 1), ct);
            if (claimed == 0) continue; // paused/cancelled in the claim window; try the next
            lock (_stateLock) _running[candidate.Id] = new RunningEntry { MediaFileId = candidate.MediaFileId };
            return candidate.Id;
        }
        return null;
    }

    /// <summary>Runs one claimed job to a settled state. Cancellation is settled by intent:
    /// pause -&gt; Paused, cancel -&gt; Cancelled, host shutdown -&gt; back to Queued. The temp
    /// output is discarded in every cancellation case; the original is untouched.</summary>
    public async Task RunJobAsync(int jobId, CancellationToken hostToken)
    {
        RunningEntry? entry;
        lock (_stateLock) _running.TryGetValue(jobId, out entry);
        entry ??= new RunningEntry { MediaFileId = 0 };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken, entry.Cancel.Token);
        try
        {
            await ExecuteJobAsync(jobId, linked.Token);
        }
        catch (OperationCanceledException)
        {
            var intent = entry.Intent;
            await SettleCancelledAsync(jobId, intent);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Re-encode job {JobId} failed unexpectedly", jobId);
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                "Failed unexpectedly: " + ex.Message + " Original untouched.", null);
        }
        finally
        {
            lock (_stateLock) _running.Remove(jobId);
            entry.Cancel.Dispose();
        }
    }

    private async Task SettleCancelledAsync(int jobId, string intent)
    {
        try { await SettleCancelledCoreAsync(jobId, intent); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not settle cancelled re-encode job {JobId}", jobId); }
    }

    private async Task SettleCancelledCoreAsync(int jobId, string intent)
    {
        await using var db = await _db.CreateDbContextAsync(CancellationToken.None);
        var job = await db.ReencodeJobs.FirstOrDefaultAsync(j => j.Id == jobId, CancellationToken.None);
        if (job is null) return;
        if (!string.IsNullOrEmpty(job.TempPath))
        {
            try { if (File.Exists(job.TempPath)) File.Delete(job.TempPath); } catch (IOException) { /* temp */ }
            job.TempPath = null;
        }
        job.ProgressPercent = 0;
        job.EtaSeconds = null;
        switch (intent)
        {
            case "pause":
                job.Status = ReencodeJobStatus.Paused;
                job.Message = "Paused; temp output discarded. Resume re-encodes from the start.";
                break;
            case "cancel":
                job.Status = ReencodeJobStatus.Cancelled;
                job.FinishedUtc = _time.GetUtcNow();
                job.Message = "Cancelled; temp output discarded, original untouched.";
                break;
            default:
                job.Status = ReencodeJobStatus.Queued;
                job.Message = "Interrupted by shutdown; queued again.";
                break;
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SettleAsync(int jobId, ReencodeJobStatus status, string message, string? logTail)
    {
        try { await SettleCoreAsync(jobId, status, message, logTail); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not settle re-encode job {JobId} as {Status}", jobId, status); }
    }

    private async Task SettleCoreAsync(int jobId, ReencodeJobStatus status, string message, string? logTail)
    {
        await using var db = await _db.CreateDbContextAsync(CancellationToken.None);
        var job = await db.ReencodeJobs.FirstOrDefaultAsync(j => j.Id == jobId, CancellationToken.None);
        if (job is null) return;
        job.Status = status;
        job.Message = message;
        if (logTail is not null) job.LogTail = logTail;
        job.EtaSeconds = null;
        if (status is ReencodeJobStatus.Done) job.ProgressPercent = 100;
        if (status is not ReencodeJobStatus.Running) job.FinishedUtc = _time.GetUtcNow();
        await db.SaveChangesAsync(CancellationToken.None);
    }

    // ---------- encode execution ----------

    /// <summary>ffmpeg arguments for one encode. All audio, subtitle and attachment streams are
    /// copied (image subtitles like PGS copy fine into mkv, which is always the output
    /// container); chapters are mapped explicitly; data streams are deliberately dropped
    /// because they routinely break mkv muxing. Only the first video stream is encoded, so an
    /// attached cover picture is not treated as the movie. Resolution is kept (with a 1px
    /// even-dimension guard) unless a downscale cap applies; never upscaled.</summary>
    public static IReadOnlyList<string> BuildEncodeArgs(
        string sourcePath, string tempPath, string encoder, int quality, int maxHeight, int? sourceHeight)
    {
        var filter = maxHeight > 0 && sourceHeight is int h && h > maxHeight
            ? $"scale=-2:{maxHeight}"
            : "scale=trunc(iw/2)*2:trunc(ih/2)*2";
        return ["-hide_banner", "-nostdin", "-y",
            "-i", sourcePath,
            "-map", "0:v:0", "-map", "0:a?", "-map", "0:s?", "-map", "0:t?",
            "-c:v", encoder, .. EncoderProbe.QualityArgs(encoder, quality),
            "-vf", filter,
            "-c:a", "copy", "-c:s", "copy", "-c:t", "copy",
            "-map_chapters", "0",
            "-max_muxing_queue_size", "4096",
            "-progress", "pipe:1", "-nostats",
            tempPath];
    }

    public enum VerifyVerdict { Ok, DiscardNotSmaller, Failed }

    /// <summary>
    /// Verification before any swap: duration within ±1% or ±2s (whichever is larger), a video
    /// stream in the target codec at the expected height (downscale cap or source height,
    /// ±2px for the even-dimension guard), identical audio/subtitle track counts, and at least
    /// the minimum savings. Anything else leaves the original exactly as it was.
    /// </summary>
    public static (VerifyVerdict Verdict, string Message) Verify(
        ProbeResult source, ProbeResult output, long sourceSizeBytes, long outputSizeBytes,
        string targetCodec, int maxHeight, int minSavingsPercent)
    {
        if (output.VideoCodec is null
            || !output.VideoCodec.Equals(targetCodec, StringComparison.OrdinalIgnoreCase))
            return (VerifyVerdict.Failed,
                $"Output video codec is {output.VideoCodec ?? "missing"}, expected {targetCodec}. Original untouched.");
        if (source.DurationSeconds is double sourceDuration && output.DurationSeconds is double outputDuration)
        {
            var tolerance = Math.Max(2.0, sourceDuration * 0.01);
            if (Math.Abs(outputDuration - sourceDuration) > tolerance)
                return (VerifyVerdict.Failed,
                    $"Output duration {outputDuration:0.0}s differs from source {sourceDuration:0.0}s by more than {tolerance:0.0}s. Original untouched.");
        }
        else
        {
            return (VerifyVerdict.Failed, "Could not verify output duration. Original untouched.");
        }
        var expectedHeight = maxHeight > 0 && source.VideoHeight is int sh && sh > maxHeight
            ? maxHeight : source.VideoHeight;
        if (expectedHeight is int expected && output.VideoHeight is int actualHeight
            && Math.Abs(actualHeight - expected) > 2)
            return (VerifyVerdict.Failed,
                $"Output height {actualHeight}px, expected {expected}px. Original untouched.");
        if (output.AudioTracks.Count != source.AudioTracks.Count)
            return (VerifyVerdict.Failed,
                $"Output has {output.AudioTracks.Count} audio track(s), source has {source.AudioTracks.Count}. Original untouched.");
        if (output.SubtitleTracks.Count != source.SubtitleTracks.Count)
            return (VerifyVerdict.Failed,
                $"Output has {output.SubtitleTracks.Count} subtitle track(s), source has {source.SubtitleTracks.Count}. Original untouched.");
        var savingsPercent = sourceSizeBytes > 0
            ? (sourceSizeBytes - outputSizeBytes) * 100.0 / sourceSizeBytes : 0;
        if (savingsPercent < minSavingsPercent)
            return (VerifyVerdict.DiscardNotSmaller,
                $"Output was only {savingsPercent:0.0}% smaller (minimum {minSavingsPercent}%), so it was discarded and the original kept.");
        return (VerifyVerdict.Ok, $"Verified: {savingsPercent:0.0}% smaller, duration and tracks match.");
    }

    /// <summary>
    /// Final filename with quality tags updated to reality: REMUX is removed (the result is an
    /// encode, so "BluRay REMUX" becomes "BluRay"), the old codec token becomes x265/AV1 (or is
    /// appended when the name carried none), a downscale updates the resolution token, and the
    /// extension becomes .mkv. The rest of the name is left exactly as it was.
    /// </summary>
    public static string FinalFileName(string sourcePath, string targetCodec, int? outputHeight)
    {
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var codecToken = targetCodec == "av1" ? "AV1" : "x265";
        stem = Regex.Replace(stem, @"(?i)[.\s_-]REMUX(?=[.\s_-]|$)", "");
        stem = Regex.Replace(stem, @"(?i)REMUX[.\s_-]", "");
        var codecPattern = @"(?i)\b(x264|h\.?264|avc|x265|h\.?265|hevc|av1|xvid|divx)\b";
        if (Regex.IsMatch(stem, codecPattern))
            stem = new Regex(codecPattern).Replace(stem, codecToken, 1);
        else
            stem = stem + "." + codecToken;
        if (outputHeight is int height)
        {
            var resClass = height >= 1600 ? 2160 : height >= 900 ? 1080 : height >= 600 ? 720 : 480;
            stem = new Regex(@"(?i)\b(2160|1440|1080|720|480)p\b").Replace(stem, resClass + "p", 1);
        }
        stem = Regex.Replace(stem, @"[._-]{2,}", m => m.Value.Contains('.') ? "." : "-");
        return stem.Trim('.', ' ', '-', '_') + ".mkv";
    }

    private async Task<ProbeResult> ProbeFileAsync(string ffprobe, string path, CancellationToken ct)
    {
        var run = await _runner.RunAsync(ffprobe,
            ["-v", "error", "-show_streams", "-show_format", "-of", "json", path],
            TimeSpan.FromSeconds(60), ct);
        if (run.TimedOut) throw new InvalidOperationException("ffprobe timed out reading " + path);
        if (!run.Success)
            throw new InvalidOperationException(
                $"ffprobe failed on {Path.GetFileName(path)}: {LastMeaningfulLine(run.StdErr) ?? "exit " + run.ExitCode}");
        return FfprobeParser.Parse(run.StdOut);
    }

    private async Task ExecuteJobAsync(int jobId, CancellationToken ct)
    {
        ReencodeJob job;
        MediaFile? row;
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            job = await LoadJobAsync(db, jobId, ct);
            row = await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == job.MediaFileId, ct);
        }

        // Preflight, before any encode work: identity, seeding, quarantine, tools. Every
        // failure here is a clean Failed/Skipped with the original untouched.
        if (row is null || row.Status != MediaFileStatus.Present)
        {
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                "Library file is no longer present; nothing was encoded.", null);
            return;
        }
        if (!string.Equals(row.Path, job.SourcePath, StringComparison.Ordinal)
            || row.SizeBytes != job.SourceSizeBytes)
        {
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                "File changed since it was queued (path or size); re-preview before encoding. Original untouched.", null);
            return;
        }
        var sourceInfo = new FileInfo(job.SourcePath);
        if (!sourceInfo.Exists || sourceInfo.Length != job.SourceSizeBytes)
        {
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                "File on disk changed since it was queued; re-preview before encoding. Original untouched.", null);
            return;
        }
        var (seedingBlocked, _) = await _seeding.CheckAsync([(job.MediaFileId, job.SourcePath)], ct);
        if (seedingBlocked.TryGetValue(job.MediaFileId, out var seedingReason))
        {
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                seedingReason + ". Nothing was encoded.", null);
            return;
        }
        var recycleBin = await _settings.GetAsync(SettingKeys.RecycleBin, ct);
        if (RecycleBin.Problem(recycleBin, job.SourcePath) is string quarantineProblem)
        {
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                quarantineProblem + ". Originals are quarantined there, never deleted, so nothing was encoded.", null);
            return;
        }
        var ffmpeg = await _tools.FindToolPathAsync("ffmpeg", ct);
        var ffprobe = await _tools.FindToolPathAsync("ffprobe", ct);
        if (ffmpeg is null || ffprobe is null)
        {
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                "ffmpeg/ffprobe not found; nothing was encoded.", null);
            return;
        }
        if (!HasFreeSpace(job.SourcePath, job.SourceSizeBytes / 2))
        {
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                "Not enough free space beside the source for the encode temp file; nothing was encoded.", null);
            return;
        }

        ProbeResult sourceProbe;
        try
        {
            sourceProbe = await ProbeFileAsync(ffprobe, job.SourcePath, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ProbeParseException)
        {
            await SettleAsync(jobId, ReencodeJobStatus.Failed, ex.Message + " Nothing was encoded.", null);
            return;
        }
        if (job.SkipHdr && sourceProbe.IsHdr)
        {
            await SettleAsync(jobId, ReencodeJobStatus.Skipped,
                $"Skipped: HDR source ({sourceProbe.ColorTransfer}) and skip-HDR is on for this job. " +
                "Turn skip-HDR off in the rule to encode HDR files (metadata handling varies by encoder).", null);
            return;
        }

        var directory = Path.GetDirectoryName(job.SourcePath) ?? ".";
        var tempPath = Path.Combine(directory,
            Path.GetFileNameWithoutExtension(job.SourcePath) + ".onearr-encode-" + job.Id + ".mkv");
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            var tracked = await LoadJobAsync(db, jobId, ct);
            tracked.TempPath = tempPath;
            await db.SaveChangesAsync(ct);
        }
        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { /* ffmpeg -y overwrites */ }

        // Encode, streaming progress. stderr is kept as a bounded tail for the failure log.
        var parser = new FfmpegProgressParser();
        var stderrTail = new Queue<string>();
        var lastProgressWrite = DateTimeOffset.MinValue;
        var lastPercent = -1.0;
        void OnProgressLine(string line)
        {
            parser.Feed(line);
            var percent = parser.Percent(sourceProbe.DurationSeconds);
            if (percent is not double p) return;
            var now = _time.GetUtcNow();
            if (Math.Abs(p - lastPercent) < 1 && now - lastProgressWrite < TimeSpan.FromSeconds(5)) return;
            lastPercent = p;
            lastProgressWrite = now;
            var eta = parser.EtaSeconds(sourceProbe.DurationSeconds);
            _ = UpdateProgressAsync(jobId, p, eta);
        }
        void OnStderrLine(string line)
        {
            lock (stderrTail)
            {
                stderrTail.Enqueue(line);
                while (stderrTail.Count > 60) stderrTail.Dequeue();
            }
        }

        var timeout = TimeSpan.FromHours(24);
        var run = await _runner.RunStreamingAsync(ffmpeg,
            BuildEncodeArgs(job.SourcePath, tempPath, job.Encoder, job.Quality, job.MaxHeight, sourceProbe.VideoHeight),
            timeout, OnProgressLine, OnStderrLine, ct);
        string LogTail()
        {
            lock (stderrTail) return Truncate(string.Join("\n", stderrTail), 4000);
        }
        if (!run.Success || !File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
        {
            TryDelete(tempPath);
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                run.TimedOut
                    ? "Encode timed out; temp output discarded, original untouched."
                    : $"ffmpeg failed (exit {run.ExitCode}); temp output discarded, original untouched. See the job log.",
                LogTail());
            return;
        }

        // Verify before anything moves.
        ProbeResult outputProbe;
        try
        {
            outputProbe = await ProbeFileAsync(ffprobe, tempPath, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ProbeParseException)
        {
            TryDelete(tempPath);
            await SettleAsync(jobId, ReencodeJobStatus.Failed,
                "Output could not be verified: " + ex.Message + " Temp discarded, original untouched.", LogTail());
            return;
        }
        var outputSize = new FileInfo(tempPath).Length;
        var (verdict, verifyMessage) = Verify(sourceProbe, outputProbe, job.SourceSizeBytes, outputSize,
            job.TargetCodec, job.MaxHeight, job.MinSavingsPercent);
        if (verdict != VerifyVerdict.Ok)
        {
            TryDelete(tempPath);
            await SettleAsync(jobId,
                verdict == VerifyVerdict.DiscardNotSmaller
                    ? ReencodeJobStatus.DiscardedNotSmaller : ReencodeJobStatus.Failed,
                verifyMessage, LogTail());
            return;
        }

        var hdrNote = sourceProbe.IsHdr
            ? " HDR source encoded at operator opt-in; HDR metadata preservation depends on the encoder."
            : "";
        await SwapAsync(job, tempPath, outputProbe, outputSize, recycleBin!, verifyMessage + hdrNote, LogTail(), ct);
    }

    private async Task UpdateProgressAsync(int jobId, double percent, long? etaSeconds)
    {
        try
        {
            await using var db = await _db.CreateDbContextAsync(CancellationToken.None);
            var job = await db.ReencodeJobs.FirstOrDefaultAsync(j => j.Id == jobId, CancellationToken.None);
            if (job is null || job.Status != ReencodeJobStatus.Running) return;
            job.ProgressPercent = Math.Round(percent, 1);
            job.EtaSeconds = etaSeconds;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not record encode progress for job {JobId}", jobId);
        }
    }

    private static bool HasFreeSpace(string path, long neededBytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return true;
            return new DriveInfo(root).AvailableFreeSpace > neededBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true; // Unknown free space must not block; ffmpeg reports ENOSPC honestly.
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { /* temp */ }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[^max..];

    /// <summary>
    /// The swap, after verification: original -&gt; quarantine (same QuarantinedFile mechanism as
    /// duplicate removal; sidecars stay in the library and are renamed to the new stem), then
    /// temp -&gt; final by rename on the same volume, then the MediaFile row is updated from the
    /// output probe. If the rename into place fails, the original is moved back from quarantine
    /// and the job fails with both paths named. If the database write fails after the files
    /// swapped, the job message names the quarantine and final paths so the state is
    /// recoverable by hand — it is never reported as a clean success or a clean failure.
    /// </summary>
    private async Task SwapAsync(ReencodeJob job, string tempPath, ProbeResult outputProbe,
        long outputSize, string recycleBin, string verifyMessage, string logTail, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(job.SourcePath) ?? ".";
        var finalName = FinalFileName(job.SourcePath, job.TargetCodec, outputProbe.VideoHeight);
        var finalPath = Path.Combine(directory, finalName);
        var samePath = string.Equals(finalPath, job.SourcePath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (!samePath && (File.Exists(finalPath) || Directory.Exists(finalPath)))
        {
            TryDelete(tempPath);
            await SettleAsync(job.Id, ReencodeJobStatus.Failed,
                $"Final path already exists ({finalPath}); temp output discarded, original untouched.", logTail);
            return;
        }
        // Another library row already claiming the final path would collide on PathKey.
        var finalKey = LibraryPaths.Key(finalPath, OperatingSystem.IsWindows());
        await using (var check = await _db.CreateDbContextAsync(ct))
        {
            if (await check.MediaFiles.AnyAsync(f => f.PathKey == finalKey && f.Id != job.MediaFileId, ct))
            {
                TryDelete(tempPath);
                await SettleAsync(job.Id, ReencodeJobStatus.Failed,
                    $"Another library file already uses {finalPath}; temp output discarded, original untouched.", logTail);
                return;
            }
        }

        var sidecars = Subtitles.Sidecars(job.SourcePath);
        var now = _time.GetUtcNow();
        string quarantinePath;
        try
        {
            quarantinePath = RecycleBin.Move(recycleBin, job.SourcePath, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tempPath);
            await SettleAsync(job.Id, ReencodeJobStatus.Failed,
                "Could not move the original to quarantine: " + ex.Message + " Temp discarded, original untouched.", logTail);
            return;
        }

        try
        {
            File.Move(tempPath, finalPath, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Roll the original back so the library is exactly as it was.
            string rollback;
            try
            {
                File.Move(quarantinePath, job.SourcePath, overwrite: false);
                rollback = "The original was moved back from quarantine.";
            }
            catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException)
            {
                rollback = $"The original could not be moved back and is held in quarantine at {quarantinePath} ({rollbackEx.Message}).";
            }
            TryDelete(tempPath);
            await SettleAsync(job.Id, ReencodeJobStatus.Failed,
                $"Could not rename the encode into place: {ex.Message} {rollback}", logTail);
            return;
        }

        // Sidecars follow the new stem. A sidecar that cannot move is reported, not fatal:
        // the video swap is already verified and in place.
        var sidecarNotes = new List<string>();
        var oldStem = Path.GetFileNameWithoutExtension(job.SourcePath);
        var newStem = Path.GetFileNameWithoutExtension(finalName);
        if (!string.Equals(oldStem, newStem, StringComparison.Ordinal))
        {
            foreach (var sidecar in sidecars)
            {
                var sidecarName = Path.GetFileName(sidecar);
                var suffix = sidecarName.StartsWith(oldStem, StringComparison.OrdinalIgnoreCase)
                    ? sidecarName[oldStem.Length..] : Path.GetExtension(sidecarName);
                var target = Path.Combine(directory, newStem + suffix);
                try
                {
                    if (File.Exists(target))
                        sidecarNotes.Add($"subtitle {sidecarName} left in place (target exists)");
                    else
                        File.Move(sidecar, target, overwrite: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    sidecarNotes.Add($"subtitle {sidecarName} could not be renamed: {ex.Message}");
                }
            }
        }

        var saved = (job.SourceSizeBytes - outputSize) * 100.0 / job.SourceSizeBytes;
        var message = $"Re-encoded with {job.Encoder} at quality {job.Quality}: " +
                      $"{DuplicateService.FormatSize(job.SourceSizeBytes)} -> {DuplicateService.FormatSize(outputSize)} " +
                      $"({saved:0.0}% smaller). {verifyMessage} Original held in quarantine at {quarantinePath} " +
                      "until the retention purge; undo from the quarantine list refuses while the replacement " +
                      "occupies the original path." +
                      (sidecarNotes.Count > 0 ? " " + string.Join("; ", sidecarNotes) + "." : "");
        try
        {
            await using var db = await _db.CreateDbContextAsync(CancellationToken.None);
            var trackedJob = await LoadJobAsync(db, job.Id, CancellationToken.None);
            var trackedRow = await db.MediaFiles.FirstOrDefaultAsync(f => f.Id == job.MediaFileId, CancellationToken.None);
            db.QuarantinedFiles.Add(new QuarantinedFile
            {
                MediaFileId = job.MediaFileId,
                OriginalPath = job.SourcePath,
                QuarantinePath = quarantinePath,
                SizeBytes = job.SourceSizeBytes,
                SidecarsJson = "[]",
                Reason = $"Re-encoded to {job.TargetCodec} with {job.Encoder} — original of {finalName} " +
                         $"({DuplicateService.FormatSize(job.SourceSizeBytes)} -> {DuplicateService.FormatSize(outputSize)})",
                State = QuarantineState.Held,
                QuarantinedAtUtc = now,
            });
            if (trackedRow is not null)
            {
                trackedRow.Path = finalPath;
                trackedRow.PathKey = finalKey;
                trackedRow.SizeBytes = outputSize;
                trackedRow.Status = MediaFileStatus.Present;
                trackedRow.LastVerifiedUtc = now;
                // No longer a remux: the replacement is an encode of the same source.
                if (string.Equals(trackedRow.Source, "remux", StringComparison.OrdinalIgnoreCase))
                    trackedRow.Source = "bluray";
                // Row updated from the verification probe of the output (the same bytes now
                // at the final path), so probe data describes the replacement, not the original.
                trackedRow.VideoCodec = outputProbe.VideoCodec;
                trackedRow.VideoWidth = outputProbe.VideoWidth;
                trackedRow.VideoHeight = outputProbe.VideoHeight;
                trackedRow.BitrateBps = outputProbe.BitrateBps
                    ?? (outputProbe.DurationSeconds is double d && d > 0 ? (long)(outputSize * 8.0 / d) : null);
                trackedRow.DurationSeconds = outputProbe.DurationSeconds;
                trackedRow.Container = outputProbe.Container ?? "matroska";
                trackedRow.ColorTransfer = outputProbe.ColorTransfer;
                trackedRow.AudioTracksJson = JsonSerializer.Serialize(outputProbe.AudioTracks, Json);
                trackedRow.SubtitleTracksJson = JsonSerializer.Serialize(outputProbe.SubtitleTracks, Json);
                trackedRow.ProbedAtUtc = now;
                trackedRow.ProbeError = null;
                trackedRow.SampledHash = null;
                trackedRow.SampledHashSizeBytes = null;
                trackedRow.SampledHashMtimeTicks = null;
                var resolutionClass = DuplicateService.ResolutionClass(trackedRow);
                if (resolutionClass > 0) trackedRow.Resolution = resolutionClass;
            }
            trackedJob.Status = ReencodeJobStatus.Done;
            trackedJob.ProgressPercent = 100;
            trackedJob.EtaSeconds = null;
            trackedJob.TempPath = null;
            trackedJob.OutputPath = finalPath;
            trackedJob.OutputSizeBytes = outputSize;
            trackedJob.QuarantinePath = quarantinePath;
            trackedJob.Message = message;
            trackedJob.LogTail = logTail;
            trackedJob.FinishedUtc = now;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Re-encode job {JobId} swapped files but the database write failed", job.Id);
            await SettleAsync(job.Id, ReencodeJobStatus.Failed,
                $"Files were swapped (replacement at {finalPath}, original in quarantine at {quarantinePath}) " +
                $"but recording it failed: {ex.Message} Rescan the library to reconcile the row.", logTail);
            return;
        }
        _log.LogInformation("Re-encoded {SourcePath} -> {FinalPath} ({SourceSize} -> {OutputSize} bytes); original quarantined at {QuarantinePath}",
            job.SourcePath, finalPath, job.SourceSizeBytes, outputSize, quarantinePath);
    }
}

/// <summary>Hosted wrapper for the re-encoder queue loop. Its own service, not a scheduler
/// tick: encodes run for hours and must never block queue sync, imports or searches.</summary>
public sealed class ReencoderWorker : BackgroundService
{
    private readonly ReencoderService _reencoder;
    private readonly ILogger<ReencoderWorker> _log;

    public ReencoderWorker(ReencoderService reencoder, ILogger<ReencoderWorker> log)
    {
        _reencoder = reencoder;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish starting and migrations settle before recovery/claims.
        try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
        catch (OperationCanceledException) { return; }
        try { await _reencoder.RunWorkerAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { /* shutdown */ }
        catch (Exception ex) { _log.LogWarning(ex, "Re-encoder worker stopped unexpectedly"); }
    }
}
