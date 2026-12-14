using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OneArr.Application;
using OneArr.Domain;
using OneArr.Infrastructure.Media;
using OneArr.Infrastructure.Persistence;
using OneArr.Infrastructure.Services;

namespace OneArr.Tests;

/// <summary>
/// Re-encoder. The process runner and download client are fakes throughout: no real ffmpeg
/// runs and no real media is touched — encodes "write" temp files of a chosen size and probes
/// return fixture JSON. Covers encoder listing/test verdicts (listed is not usable), rule
/// matching and estimates, preview blocking (seeding, quarantine, already queued), enqueue
/// revalidation, queue transitions including pause/cancel of a running encode, restart
/// recovery, schedule windows, verification accept/reject (duration, tracks, savings), and
/// the quarantine swap with rename and sidecars.
/// </summary>
public class ReencoderTests
{
    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 13, 21, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class FakeDownloadClient : IDownloadClient
    {
        public Func<DownloadClientConfig, string, IReadOnlyList<DownloadClientItem>> Handler { get; set; }
            = (_, _) => [];
        public Task<string> AddAsync(DownloadClientConfig client, string link, string category, CancellationToken ct)
            => throw new NotImplementedException();
        public Task<IReadOnlyList<DownloadClientItem>> ListAsync(DownloadClientConfig client, string category, CancellationToken ct)
            => Task.FromResult(Handler(client, category));
    }

    private const string EncodersOutput = """
        Encoders:
         V..... = Video
         A..... = Audio
         S..... = Subtitle
         .F.... = Frame-level multithreading
         ..S... = Slice-level multithreading
         ...X.. = Codec is experimental
         ....B. = Supports draw_horiz_band
         .....D = Supports direct rendering method 1
         ------
         V....D hevc_nvenc           NVIDIA NVENC hevc encoder (codec hevc)
         V....D hevc_qsv             HEVC (Intel Quick Sync Video acceleration) (codec hevc)
         V....D libx265              libx265 H.265 / HEVC (codec hevc)
         V....D libsvtav1            SVT-AV1 encoder (codec av1)
         A....D aac                  AAC (Advanced Audio Coding)
         A....D libopus              libopus Opus (codec opus)
        """;

    private static string ProbeJson(string codec, int width = 1920, int height = 1080,
        double duration = 7200, int audio = 1, int subtitles = 1, string color = "bt709")
    {
        var streams = new List<string>
        {
            $$"""{ "codec_name": "{{codec}}", "codec_type": "video", "width": {{width}}, "height": {{height}}, "color_transfer": "{{color}}", "disposition": { "attached_pic": 0 } }""",
        };
        for (var i = 0; i < audio; i++)
            streams.Add("""{ "codec_name": "ac3", "codec_type": "audio", "channels": 6, "tags": { "language": "eng" } }""");
        for (var i = 0; i < subtitles; i++)
            streams.Add("""{ "codec_name": "hdmv_pgs_subtitle", "codec_type": "subtitle", "tags": { "language": "eng" }, "disposition": { "forced": 0 } }""");
        return $$"""
            { "streams": [{{string.Join(",", streams)}}],
              "format": { "format_name": "matroska,webm", "duration": "{{duration}}", "bit_rate": "20000000" } }
            """;
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public string Encoders { get; set; } = EncodersOutput;
        /// <summary>Encoder name -> test encode succeeds. Default: everything succeeds.</summary>
        public Dictionary<string, bool> TestOutcomes { get; } = new();
        public string SourceProbe { get; set; } = ProbeJson("h264");
        public string OutputProbe { get; set; } = ProbeJson("hevc");
        public int OutputSize { get; set; } = 40_000;
        public int EncodeExitCode { get; set; }
        public int EncodeCalls;
        /// <summary>When set, encodes block until cancelled (for pause/cancel tests).</summary>
        public TaskCompletionSource? EncodeGate;
        public List<IReadOnlyList<string>> EncodeArgs { get; } = new();

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            if (arguments.Contains("-version"))
            {
                var tool = fileName.Contains("ffprobe") ? "ffprobe" : "ffmpeg";
                return Task.FromResult(new ProcessResult(0, $"{tool} version 7.1-test Copyright (c) 2000-2026\n", "", false));
            }
            if (arguments.Contains("-encoders"))
                return Task.FromResult(new ProcessResult(0, Encoders, "", false));
            if (arguments.Contains("-hwaccels"))
                return Task.FromResult(new ProcessResult(0, "Hardware acceleration methods:\ncuda\nvaapi\n", "", false));
            if (arguments.Contains("lavfi"))
            {
                // Test encode: encoder name follows -c:v or -c:a; output is the last argument.
                var flag = arguments.ToList().FindIndex(a => a is "-c:v" or "-c:a");
                var encoder = arguments[flag + 1];
                var output = arguments[^1];
                if (TestOutcomes.TryGetValue(encoder, out var ok) && !ok)
                    return Task.FromResult(new ProcessResult(1, "",
                        $"[{encoder}] Cannot load libcuda.so.1\nError initializing output stream\n", false));
                File.WriteAllBytes(output, new byte[1024]);
                return Task.FromResult(new ProcessResult(0, "", "frame=90 speed=2.5x\n", false));
            }
            if (fileName.Contains("ffprobe"))
            {
                var path = arguments[^1];
                var json = path.Contains(".onearr-encode-") ? OutputProbe : SourceProbe;
                return Task.FromResult(new ProcessResult(0, json, "", false));
            }
            return Task.FromResult(new ProcessResult(0, "", "", false));
        }

        public async Task<ProcessResult> RunStreamingAsync(string fileName, IReadOnlyList<string> arguments,
            TimeSpan timeout, Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct)
        {
            Interlocked.Increment(ref EncodeCalls);
            lock (EncodeArgs) EncodeArgs.Add(arguments);
            var tempPath = arguments[^1];
            onStdOutLine?.Invoke("out_time_us=3600000000");
            onStdOutLine?.Invoke("speed=2.0x");
            onStdOutLine?.Invoke("progress=continue");
            if (EncodeGate is not null)
            {
                // Block like a long encode; cancellation (pause/cancel/shutdown) ends it.
                File.WriteAllBytes(tempPath, new byte[1000]);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            if (EncodeExitCode != 0)
            {
                onStdErrLine?.Invoke("Conversion failed!");
                return new ProcessResult(EncodeExitCode, "", "Conversion failed!\n", false);
            }
            File.WriteAllBytes(tempPath, new byte[OutputSize]);
            onStdOutLine?.Invoke("out_time_us=7200000000");
            onStdOutLine?.Invoke("progress=end");
            return new ProcessResult(0, "", "", false);
        }
    }

    private sealed class World : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "onearr-reenc-" + Guid.NewGuid().ToString("N"));
        public string Library => Path.Combine(Root, "library");
        public string Recycle => Path.Combine(Root, "recycle");
        public string ToolsDir => Path.Combine(Root, "tools");
        public IDbContextFactory<OneArrDbContext> Db { get; }
        private readonly Microsoft.Data.Sqlite.SqliteConnection _keepalive;
        public SettingsStore Settings { get; }
        public FakeTime Time { get; } = new();
        public FakeRunner Runner { get; } = new();
        public FakeDownloadClient Client { get; } = new();
        public ReencoderService Service { get; }
        private int _profileId;

        public World(bool withRecycleBin = true)
        {
            Directory.CreateDirectory(Library);
            Directory.CreateDirectory(Recycle);
            Directory.CreateDirectory(ToolsDir);
            File.WriteAllText(Path.Combine(ToolsDir, "ffmpeg"), "fake");
            File.WriteAllText(Path.Combine(ToolsDir, "ffprobe"), "fake");
            var created = TestDb.Create();
            Db = created.Factory;
            _keepalive = created.Keepalive;
            Settings = new SettingsStore(Db);
            var tools = new FfmpegToolsService(Settings, Runner,
                new FakeFactory(new FakeHandler(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound))),
                Time, NullLogger<FfmpegToolsService>.Instance, Root, "linux", "x64", "");
            Service = new ReencoderService(Db, Settings, tools, Runner, Client, Time,
                NullLogger<ReencoderService>.Instance);
            Settings.SetAsync(SettingKeys.FfmpegPath, ToolsDir).GetAwaiter().GetResult();
            if (withRecycleBin)
                Settings.SetAsync(SettingKeys.RecycleBin, Recycle).GetAwaiter().GetResult();
        }

        public ReencodeRuleDto Rule(double minSizeGb = 0) =>
            ReencodeRuleDto.Default with { MinSizeGb = minSizeGb };

        public async Task<MediaItem> AddMovieAsync(string title = "Dune", int year = 2021)
        {
            await using var db = await Db.CreateDbContextAsync();
            if (_profileId == 0)
            {
                var profile = new QualityProfile { Name = "HD-1080p" };
                db.QualityProfiles.Add(profile);
                await db.SaveChangesAsync();
                _profileId = profile.Id;
            }
            var item = new MediaItem
            {
                MediaType = MediaType.Movie, ProviderId = Guid.NewGuid().ToString("N"),
                Title = title, Year = year, QualityProfileId = _profileId,
                RootFolder = Library, HasFile = true,
            };
            db.MediaItems.Add(item);
            await db.SaveChangesAsync();
            return item;
        }

        /// <summary>Writes a real file of the given size and links it, probed as h264 1080p by default.</summary>
        public async Task<MediaFile> AddFileAsync(string name, int size, int? mediaItemId,
            Action<MediaFile>? tweak = null)
        {
            var path = Path.Combine(Library, name);
            await File.WriteAllBytesAsync(path, new byte[size]);
            return await AddRowAsync(path, size, mediaItemId, tweak);
        }

        /// <summary>Row only, no file on disk (preview tests with GB-scale sizes).</summary>
        public async Task<MediaFile> AddRowAsync(string path, long size, int? mediaItemId,
            Action<MediaFile>? tweak = null)
        {
            await using var db = await Db.CreateDbContextAsync();
            var row = new MediaFile
            {
                Path = path, PathKey = path, SizeBytes = size, Status = MediaFileStatus.Present,
                MediaItemId = mediaItemId, MatchMethod = "scan", Resolution = 1080, Source = "bluray",
                VideoCodec = "h264", VideoWidth = 1920, VideoHeight = 1080,
                BitrateBps = 20_000_000, DurationSeconds = 7200, Container = "matroska",
                ColorTransfer = "bt709", ProbedAtUtc = Time.Now,
                AudioTracksJson = """[{"codec":"ac3","channels":6,"language":"eng"}]""",
                SubtitleTracksJson = """[{"codec":"hdmv_pgs_subtitle","language":"eng","forced":false}]""",
            };
            tweak?.Invoke(row);
            db.MediaFiles.Add(row);
            await db.SaveChangesAsync();
            return row;
        }

        public async Task AddClientAsync()
        {
            await using var db = await Db.CreateDbContextAsync();
            db.DownloadClients.Add(new DownloadClientConfig
            {
                Name = "qbit", BaseUrl = "http://localhost:8080", Enabled = true,
                MovieCategory = "onearr-movies", TvCategory = "onearr-tv",
            });
            await db.SaveChangesAsync();
        }

        public async Task<ReencodeJob> WaitForJobAsync(int jobId, params ReencodeJobStatus[] settled)
        {
            for (var i = 0; i < 200; i++)
            {
                await using var db = await Db.CreateDbContextAsync();
                var job = await db.ReencodeJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
                if (settled.Contains(job.Status)) return job;
                await Task.Delay(25);
            }
            throw new TimeoutException($"Job {jobId} did not settle");
        }

        public async Task<MediaFile> ReloadFileAsync(int id)
        {
            await using var db = await Db.CreateDbContextAsync();
            return await db.MediaFiles.AsNoTracking().FirstAsync(f => f.Id == id);
        }

        public void Dispose()
        {
            _keepalive.Dispose();
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { /* temp */ }
        }
    }

    private static async Task<int> EnqueueOneAsync(World world, MediaFile file, ReencodeRuleDto? rule = null)
    {
        var result = await world.Service.EnqueueAsync(rule ?? world.Rule(),
            [new ReencodeSelection(file.Id, file.Path, file.SizeBytes)]);
        Assert.Single(result.JobIds);
        return result.JobIds[0];
    }

    // ---------- encoder capability ----------

    [Fact]
    public void Encoder_list_and_hwaccels_parse()
    {
        var listed = EncoderProbe.ParseEncoders(EncodersOutput);
        Assert.Contains("hevc_nvenc", listed);
        Assert.Contains("libx265", listed);
        Assert.Contains("libopus", listed);
        Assert.DoesNotContain("hevc_amf", listed);
        Assert.Equal(["cuda", "vaapi"],
            EncoderProbe.ParseHwaccels("Hardware acceleration methods:\ncuda\nvaapi\n"));
    }

    [Fact]
    public async Task Listed_hardware_that_fails_its_test_is_not_usable_and_auto_falls_back()
    {
        using var world = new World();
        world.Runner.TestOutcomes["hevc_nvenc"] = false;

        var before = await world.Service.GetEncodersAsync();
        // Untested hardware is never assumed: auto is software until a test proves NVENC.
        Assert.Equal("libx265", before.AutoHevcEncoder);
        Assert.Null(before.Encoders.First(e => e.Name == "hevc_nvenc").Usable);

        var tested = await world.Service.TestEncoderAsync("hevc_nvenc");
        Assert.False(tested.Usable);
        Assert.Contains("Not usable", tested.TestMessage);

        world.Time.Now = world.Time.Now.AddMinutes(2); // past the status cache
        var after = await world.Service.GetEncodersAsync();
        Assert.False(after.Encoders.First(e => e.Name == "hevc_nvenc").Usable);
        Assert.Equal("libx265", after.AutoHevcEncoder);

        // Explicitly choosing a test-failed encoder is refused with the reason.
        var rule = world.Rule() with { EncoderPreference = "hevc_nvenc" };
        var (encoder, problem) = ReencoderService.ResolveEncoder(after, rule);
        Assert.Null(encoder);
        Assert.Contains("not usable", problem);
    }

    [Fact]
    public async Task Test_encode_success_reports_speed_and_auto_prefers_hardware()
    {
        using var world = new World();
        var tested = await world.Service.TestEncoderAsync("hevc_nvenc");
        Assert.True(tested.Usable);
        Assert.Equal(2.5, tested.TestSpeed!.Value);
        var encoders = await world.Service.GetEncodersAsync();
        Assert.Equal("hevc_nvenc", encoders.AutoHevcEncoder);
        Assert.Equal("libsvtav1", encoders.AutoAv1Encoder);
    }

    [Fact]
    public void Progress_parser_reads_position_speed_percent_and_eta()
    {
        var parser = new FfmpegProgressParser();
        parser.Feed("frame=1000");
        parser.Feed("out_time_us=3600000000");
        parser.Feed("speed=2.0x");
        parser.Feed("progress=continue");
        Assert.Equal(3600, parser.PositionSeconds);
        Assert.Equal(50, parser.Percent(7200));
        Assert.Equal(1800, parser.EtaSeconds(7200));
        parser.Feed("progress=end");
        Assert.True(parser.Ended);
    }

    // ---------- rule, matching, estimates ----------

    [Fact]
    public void Rule_validation_rejects_nonsense()
    {
        Assert.Throws<ArgumentException>(() =>
            ReencoderService.ValidateRule(ReencodeRuleDto.Default with { Quality = 99 }));
        Assert.Throws<ArgumentException>(() =>
            ReencoderService.ValidateRule(ReencodeRuleDto.Default with { TargetCodec = "vp9" }));
        Assert.Throws<ArgumentException>(() =>
            ReencoderService.ValidateRule(ReencodeRuleDto.Default with { EncoderPreference = "libsvtav1" }));
        Assert.Throws<ArgumentException>(() =>
            ReencoderService.ValidateRule(ReencodeRuleDto.Default with { ScheduleStartHour = 22 }));
        Assert.Throws<ArgumentException>(() =>
            ReencoderService.ValidateRule(ReencodeRuleDto.Default with { Concurrency = 4 }));
        var ok = ReencoderService.ValidateRule(ReencodeRuleDto.Default with
            { ScheduleStartHour = 22, ScheduleEndHour = 6 });
        Assert.Equal(22, ok.ScheduleStartHour);
    }

    [Fact]
    public void Schedule_window_wraps_past_midnight()
    {
        Assert.True(ReencoderService.InScheduleWindow(23, 22, 6));
        Assert.True(ReencoderService.InScheduleWindow(3, 22, 6));
        Assert.False(ReencoderService.InScheduleWindow(12, 22, 6));
        Assert.True(ReencoderService.InScheduleWindow(12, 9, 17));
        Assert.False(ReencoderService.InScheduleWindow(17, 9, 17));
        Assert.True(ReencoderService.InScheduleWindow(12, null, null));
    }

    [Fact]
    public void Estimate_uses_bits_per_pixel_model_and_audio_allowance()
    {
        var file = new MediaFile
        {
            SizeBytes = 20_000_000_000, VideoWidth = 1920, VideoHeight = 1080,
            DurationSeconds = 7200,
            AudioTracksJson = """[{"codec":"ac3","channels":6,"language":"eng"}]""",
        };
        var estimate = ReencoderService.EstimateOutputBytes(file, ReencodeRuleDto.Default);
        // 1920*1080*24*0.085 = 4.23 Mbps video + 0.77 Mbps audio, 7200s, +1% => ~4.54 GB.
        Assert.InRange(estimate, 4_400_000_000, 4_700_000_000);
        // Higher quality number (worse) estimates smaller; AV1 smaller than HEVC.
        var worse = ReencoderService.EstimateOutputBytes(file,
            ReencodeRuleDto.Default with { Quality = 26 });
        Assert.True(worse < estimate);
        var av1 = ReencoderService.EstimateOutputBytes(file,
            ReencodeRuleDto.Default with { TargetCodec = "av1" });
        Assert.True(av1 < estimate);
    }

    [Fact]
    public async Task Preview_matches_and_excludes_with_counts()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var gb = 1024L * 1024 * 1024;
        await world.AddRowAsync("/media/big-h264.mkv", 20 * gb, movie.Id);
        await world.AddRowAsync("/media/already-hevc.mkv", 20 * gb, movie.Id, f =>
        {
            f.VideoCodec = "hevc"; f.BitrateBps = 8_000_000; // sane for 1080p
        });
        await world.AddRowAsync("/media/hevc-remux.mkv", 40 * gb, movie.Id, f =>
        {
            f.VideoCodec = "hevc"; f.Source = "remux"; f.BitrateBps = 60_000_000;
            f.VideoWidth = 3840; f.VideoHeight = 2160; f.Resolution = 2160;
        });
        await world.AddRowAsync("/media/small.mkv", 2 * gb, movie.Id);
        await world.AddRowAsync("/media/unprobed.mkv", 20 * gb, movie.Id, f =>
        {
            f.ProbedAtUtc = null; f.VideoCodec = null;
        });
        await world.AddRowAsync("/media/hdr.mkv", 20 * gb, movie.Id, f => f.ColorTransfer = "smpte2084");

        var preview = await world.Service.PreviewAsync(world.Rule(minSizeGb: 8));
        Assert.Equal(2, preview.Files.Count); // big h264 + hevc remux over the ceiling
        Assert.All(preview.Files, f => Assert.Null(f.BlockedReason));
        Assert.Equal(1, preview.UnprobedCount);
        Assert.Equal(1, preview.ExcludedCounts["already hevc at a sane bitrate"]);
        Assert.Equal(1, preview.ExcludedCounts["below minimum size"]);
        Assert.Equal(1, preview.ExcludedCounts["HDR (skip-HDR is on)"]);
        Assert.True(preview.TotalEstimatedSavingsBytes > 0);
        Assert.Equal("libx265", preview.ResolvedEncoder);
    }

    [Fact]
    public async Task Preview_blocks_seeding_and_missing_quarantine()
    {
        using var world = new World(withRecycleBin: false);
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);

        var preview = await world.Service.PreviewAsync(world.Rule());
        var blocked = Assert.Single(preview.Files);
        Assert.Contains("recycle bin", blocked.BlockedReason);

        await world.Settings.SetAsync(SettingKeys.RecycleBin, world.Recycle);
        await world.AddClientAsync();
        world.Client.Handler = (_, category) => category == "onearr-movies"
            ? [new DownloadClientItem("hash", "Dune", "uploading", 1, file.Path, category, file.SizeBytes)]
            : [];
        preview = await world.Service.PreviewAsync(world.Rule());
        blocked = Assert.Single(preview.Files);
        Assert.Contains("seeding", blocked.BlockedReason);

        // Enqueue revalidates: the seeding file is skipped, never queued.
        var result = await world.Service.EnqueueAsync(world.Rule(),
            [new ReencodeSelection(file.Id, file.Path, file.SizeBytes)]);
        Assert.Empty(result.JobIds);
        Assert.Single(result.Skipped);
    }

    [Fact]
    public async Task Enqueue_skips_stale_selections()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        var result = await world.Service.EnqueueAsync(world.Rule(),
            [new ReencodeSelection(file.Id, file.Path, file.SizeBytes + 1)]);
        Assert.Empty(result.JobIds);
        Assert.Contains("changed since preview", result.Skipped[0].Message);
    }

    // ---------- verification (pure) ----------

    private static ProbeResult Probe(string codec, double duration = 7200, int height = 1080,
        int audio = 1, int subtitles = 1) => new(
        codec, 1920, height, 10_000_000, duration, "matroska",
        Enumerable.Range(0, audio).Select(_ => new AudioTrackInfo("ac3", 6, "eng")).ToList(),
        Enumerable.Range(0, subtitles).Select(_ => new SubtitleTrackInfo("hdmv_pgs_subtitle", "eng", false)).ToList(),
        "bt709");

    [Fact]
    public void Verification_accepts_and_rejects()
    {
        var source = Probe("h264");
        var (verdict, _) = ReencoderService.Verify(source, Probe("hevc"), 100_000, 40_000, "hevc", 0, 15);
        Assert.Equal(ReencoderService.VerifyVerdict.Ok, verdict);

        (verdict, var message) = ReencoderService.Verify(
            source, Probe("hevc", duration: 7000), 100_000, 40_000, "hevc", 0, 15);
        Assert.Equal(ReencoderService.VerifyVerdict.Failed, verdict);
        Assert.Contains("duration", message);

        (verdict, message) = ReencoderService.Verify(
            source, Probe("hevc", subtitles: 0), 100_000, 40_000, "hevc", 0, 15);
        Assert.Equal(ReencoderService.VerifyVerdict.Failed, verdict);
        Assert.Contains("subtitle", message);

        (verdict, _) = ReencoderService.Verify(source, Probe("hevc"), 100_000, 95_000, "hevc", 0, 15);
        Assert.Equal(ReencoderService.VerifyVerdict.DiscardNotSmaller, verdict);

        (verdict, _) = ReencoderService.Verify(source, Probe("h264"), 100_000, 40_000, "hevc", 0, 15);
        Assert.Equal(ReencoderService.VerifyVerdict.Failed, verdict);
    }

    [Fact]
    public void Final_name_updates_tags_to_reality()
    {
        Assert.Equal("Dune.2021.2160p.BluRay.x265.mkv",
            ReencoderService.FinalFileName("/media/Dune.2021.2160p.BluRay.REMUX.x264.mkv", "hevc", 2160));
        Assert.Equal("Movie.2020.1080p.WEB-DL.AV1.mkv",
            ReencoderService.FinalFileName("/media/Movie.2020.2160p.WEB-DL.x264.mp4", "av1", 1080));
        Assert.Equal("Plain Name.x265.mkv",
            ReencoderService.FinalFileName("/media/Plain Name.mkv", "hevc", 1080));
    }

    [Fact]
    public void Encode_args_copy_audio_subtitles_and_chapters()
    {
        var args = ReencoderService.BuildEncodeArgs("/media/in.mkv", "/media/out.mkv", "libx265", 20, 0, 1080);
        var joined = string.Join(" ", args);
        Assert.Contains("-map 0:v:0", joined);
        Assert.Contains("-map 0:a?", joined);
        Assert.Contains("-map 0:s?", joined);
        Assert.Contains("-c:a copy", joined);
        Assert.Contains("-c:s copy", joined);
        Assert.Contains("-map_chapters 0", joined);
        Assert.Contains("-crf 20", joined);
        Assert.Contains("-progress pipe:1", joined);
        var downscale = ReencoderService.BuildEncodeArgs("/media/in.mkv", "/media/out.mkv", "hevc_nvenc", 22, 1080, 2160);
        Assert.Contains("scale=-2:1080", string.Join(" ", downscale));
        Assert.Contains("-cq 22", string.Join(" ", downscale));
    }

    // ---------- execution: swap, discard, failure ----------

    [Fact]
    public async Task Verified_encode_swaps_and_quarantines_original_with_sidecar_rename()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.2160p.BluRay.REMUX.x264.mkv", 100_000, movie.Id,
            f => { f.Source = "remux"; f.Resolution = 2160; f.VideoWidth = 3840; f.VideoHeight = 2160; });
        var sidecar = Path.Combine(world.Library, "Dune.2021.2160p.BluRay.REMUX.x264.en.srt");
        await File.WriteAllTextAsync(sidecar, "subs");
        world.Runner.SourceProbe = ProbeJson("h264", 3840, 2160);
        world.Runner.OutputProbe = ProbeJson("hevc", 3840, 2160);

        var jobId = await EnqueueOneAsync(world, file);
        await world.Service.PumpAsync(CancellationToken.None);
        var job = await world.WaitForJobAsync(jobId, ReencodeJobStatus.Done);

        var finalPath = Path.Combine(world.Library, "Dune.2021.2160p.BluRay.x265.mkv");
        Assert.Equal(finalPath, job.OutputPath);
        Assert.True(File.Exists(finalPath));
        Assert.False(File.Exists(file.Path));
        Assert.NotNull(job.QuarantinePath);
        Assert.True(File.Exists(job.QuarantinePath));
        Assert.Equal(100_000, new FileInfo(job.QuarantinePath!).Length);
        Assert.True(File.Exists(Path.Combine(world.Library, "Dune.2021.2160p.BluRay.x265.en.srt")));
        Assert.False(File.Exists(sidecar));

        var row = await world.ReloadFileAsync(file.Id);
        Assert.Equal(finalPath, row.Path);
        Assert.Equal(40_000, row.SizeBytes);
        Assert.Equal("hevc", row.VideoCodec);
        Assert.Equal("bluray", row.Source); // no longer a remux
        Assert.Equal(MediaFileStatus.Present, row.Status);

        await using var db = await world.Db.CreateDbContextAsync();
        var quarantine = await db.QuarantinedFiles.AsNoTracking().SingleAsync();
        Assert.Equal(QuarantineState.Held, quarantine.State);
        Assert.Equal(file.Path, quarantine.OriginalPath);

        // Undo through the shared quarantine mechanism restores the original alongside.
        var duplicates = new DuplicateService(world.Db, world.Settings, world.Client, world.Time,
            NullLogger<DuplicateService>.Instance);
        await duplicates.UndoAsync(quarantine.Id);
        Assert.True(File.Exists(file.Path));
        Assert.True(File.Exists(finalPath));
    }

    [Fact]
    public async Task Insufficient_savings_discards_output_and_keeps_original()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        world.Runner.OutputSize = 95_000; // only 5% smaller, minimum is 15%

        var jobId = await EnqueueOneAsync(world, file);
        await world.Service.PumpAsync(CancellationToken.None);
        var job = await world.WaitForJobAsync(jobId, ReencodeJobStatus.DiscardedNotSmaller);

        Assert.True(File.Exists(file.Path));
        Assert.Equal(100_000, new FileInfo(file.Path).Length);
        Assert.Null(job.QuarantinePath);
        Assert.Empty(Directory.EnumerateFiles(world.Library, "*.onearr-encode-*"));
        await using var db = await world.Db.CreateDbContextAsync();
        Assert.Equal(0, await db.QuarantinedFiles.CountAsync());
    }

    [Fact]
    public async Task Missing_subtitle_track_fails_verification_original_untouched()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        world.Runner.OutputProbe = ProbeJson("hevc", subtitles: 0);

        var jobId = await EnqueueOneAsync(world, file);
        await world.Service.PumpAsync(CancellationToken.None);
        var job = await world.WaitForJobAsync(jobId, ReencodeJobStatus.Failed);
        Assert.Contains("subtitle", job.Message);
        Assert.True(File.Exists(file.Path));
        Assert.Empty(Directory.EnumerateFiles(world.Library, "*.onearr-encode-*"));
    }

    [Fact]
    public async Task Ffmpeg_failure_keeps_original_and_log_tail()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        world.Runner.EncodeExitCode = 1;

        var jobId = await EnqueueOneAsync(world, file);
        await world.Service.PumpAsync(CancellationToken.None);
        var job = await world.WaitForJobAsync(jobId, ReencodeJobStatus.Failed);
        Assert.Contains("Conversion failed", job.LogTail);
        Assert.True(File.Exists(file.Path));
    }

    [Fact]
    public async Task Hdr_source_is_skipped_at_encode_time_when_probe_data_was_stale()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        // Row probed before ColorTransfer existed: unknown at preview, HDR on fresh probe.
        var file = await world.AddFileAsync("Dune.2021.2160p.BluRay.x264.mkv", 100_000, movie.Id,
            f => f.ColorTransfer = null);
        world.Runner.SourceProbe = ProbeJson("h264", color: "smpte2084");

        var jobId = await EnqueueOneAsync(world, file);
        await world.Service.PumpAsync(CancellationToken.None);
        var job = await world.WaitForJobAsync(jobId, ReencodeJobStatus.Skipped);
        Assert.Contains("HDR", job.Message);
        Assert.Equal(0, world.Runner.EncodeCalls);
        Assert.True(File.Exists(file.Path));
    }

    [Fact]
    public async Task Quarantine_preflight_refuses_before_any_encode()
    {
        using var world = new World(withRecycleBin: false);
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        // Job inserted directly (enqueue would already refuse): execution must still refuse
        // before encoding when quarantine is unavailable.
        int jobId;
        await using (var db = await world.Db.CreateDbContextAsync())
        {
            var inserted = new ReencodeJob
            {
                MediaFileId = file.Id, Status = ReencodeJobStatus.Queued,
                SourcePath = file.Path, SourceSizeBytes = file.SizeBytes,
                TargetCodec = "hevc", Quality = 20, Encoder = "libx265",
                CreatedUtc = world.Time.Now,
            };
            db.ReencodeJobs.Add(inserted);
            await db.SaveChangesAsync();
            jobId = inserted.Id;
        }
        await world.Service.PumpAsync(CancellationToken.None);
        var job = await world.WaitForJobAsync(jobId, ReencodeJobStatus.Failed);
        Assert.Contains("recycle bin", job.Message);
        Assert.Equal(0, world.Runner.EncodeCalls);
        Assert.True(File.Exists(file.Path));
    }

    // ---------- queue transitions ----------

    [Fact]
    public async Task Pause_running_encode_discards_temp_and_resume_reencodes()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        world.Runner.EncodeGate = new TaskCompletionSource();

        var jobId = await EnqueueOneAsync(world, file);
        await world.Service.PumpAsync(CancellationToken.None);
        await world.WaitForJobAsync(jobId, ReencodeJobStatus.Running);
        // Wait until the encode actually started (temp written) before pausing.
        for (var i = 0; i < 200 && world.Runner.EncodeCalls == 0; i++) await Task.Delay(25);
        Assert.Equal(1, world.Runner.EncodeCalls);

        await world.Service.PauseJobAsync(jobId);
        var job = await world.WaitForJobAsync(jobId, ReencodeJobStatus.Paused);
        Assert.Contains("Paused", job.Message);
        Assert.True(File.Exists(file.Path));
        Assert.Empty(Directory.EnumerateFiles(world.Library, "*.onearr-encode-*"));

        world.Runner.EncodeGate = null;
        await world.Service.ResumeJobAsync(jobId);
        await world.Service.PumpAsync(CancellationToken.None);
        job = await world.WaitForJobAsync(jobId, ReencodeJobStatus.Done);
        Assert.Equal(2, job.Attempts);
    }

    [Fact]
    public async Task Cancel_queued_and_queue_pause_and_schedule_window_gate_starts()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var first = await world.AddFileAsync("A.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        var second = await world.AddFileAsync("B.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        var firstJob = await EnqueueOneAsync(world, first);
        var secondJob = await EnqueueOneAsync(world, second);

        await world.Service.CancelJobAsync(firstJob);
        var cancelled = await world.WaitForJobAsync(firstJob, ReencodeJobStatus.Cancelled);
        Assert.Contains("untouched", cancelled.Message);

        // Queue-wide pause: Pump starts nothing.
        await world.Service.SetQueuePausedAsync(true);
        await world.Service.PumpAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.Equal(0, world.Runner.EncodeCalls);
        await world.Service.SetQueuePausedAsync(false);

        // Schedule window 22-6, fake local time is 21:00 UTC: outside, nothing starts.
        await world.Service.SaveRuleAsync(world.Rule() with { ScheduleStartHour = 22, ScheduleEndHour = 6 });
        await world.Service.PumpAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.Equal(0, world.Runner.EncodeCalls);

        // Inside the window it runs.
        world.Time.Now = new DateTimeOffset(2026, 12, 13, 23, 0, 0, TimeSpan.Zero);
        await world.Service.PumpAsync(CancellationToken.None);
        await world.WaitForJobAsync(secondJob, ReencodeJobStatus.Done);
    }

    [Fact]
    public async Task Restart_recovery_requeues_running_job_and_cleans_temp()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        var temp = Path.Combine(world.Library, "Dune.2021.1080p.BluRay.x264.onearr-encode-1.mkv");
        await File.WriteAllBytesAsync(temp, new byte[5000]);
        int jobId;
        await using (var db = await world.Db.CreateDbContextAsync())
        {
            var inserted = new ReencodeJob
            {
                MediaFileId = file.Id, Status = ReencodeJobStatus.Running,
                SourcePath = file.Path, SourceSizeBytes = file.SizeBytes,
                TargetCodec = "hevc", Quality = 20, Encoder = "libx265",
                TempPath = temp, ProgressPercent = 42, CreatedUtc = world.Time.Now,
            };
            db.ReencodeJobs.Add(inserted);
            await db.SaveChangesAsync();
            jobId = inserted.Id;
        }

        var recovered = await world.Service.RecoverOnStartupAsync();
        Assert.Equal(1, recovered);
        Assert.False(File.Exists(temp));
        var job = await world.WaitForJobAsync(jobId, ReencodeJobStatus.Queued);
        Assert.Equal(0, job.ProgressPercent);
        Assert.True(File.Exists(file.Path));

        // And the recovered job then encodes normally.
        await world.Service.PumpAsync(CancellationToken.None);
        await world.WaitForJobAsync(jobId, ReencodeJobStatus.Done);
    }

    [Fact]
    public async Task Retry_requeues_a_failed_job()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        var file = await world.AddFileAsync("Dune.2021.1080p.BluRay.x264.mkv", 100_000, movie.Id);
        world.Runner.EncodeExitCode = 1;
        var jobId = await EnqueueOneAsync(world, file);
        await world.Service.PumpAsync(CancellationToken.None);
        await world.WaitForJobAsync(jobId, ReencodeJobStatus.Failed);

        world.Runner.EncodeExitCode = 0;
        var retried = await world.Service.RetryJobAsync(jobId);
        Assert.Equal("Queued", retried.Status);
        await world.Service.PumpAsync(CancellationToken.None);
        await world.WaitForJobAsync(jobId, ReencodeJobStatus.Done);
    }
}
