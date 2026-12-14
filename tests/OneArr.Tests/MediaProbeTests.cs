using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OneArr.Domain;
using OneArr.Infrastructure.Media;
using OneArr.Infrastructure.Persistence;
using OneArr.Infrastructure.Services;

namespace OneArr.Tests;

/// <summary>
/// Media probing and ffmpeg acquisition. The process runner and HTTP are fakes throughout:
/// no real ffmpeg is downloaded or executed and no network is touched. Fixture ffprobe JSON
/// covers parsing; temp folders cover detection order and the staged install, including
/// checksum mismatch and zip-slip leaving no partial install behind.
/// </summary>
public class MediaProbeTests
{
    private const string FullProbeJson = """
        {
          "streams": [
            { "codec_name": "hevc", "codec_type": "video", "width": 3840, "height": 2160,
              "disposition": { "attached_pic": 0 } },
            { "codec_name": "aac", "codec_type": "audio", "channels": 2, "tags": { "language": "eng" } },
            { "codec_name": "ac3", "codec_type": "audio", "channels": 6, "tags": { "language": "und" } },
            { "codec_name": "subrip", "codec_type": "subtitle", "tags": { "language": "eng" },
              "disposition": { "forced": 0 } },
            { "codec_name": "ass", "codec_type": "subtitle", "tags": { "language": "jpn" },
              "disposition": { "forced": 1 } }
          ],
          "format": { "format_name": "matroska,webm", "duration": "5400.500000", "bit_rate": "20000000" }
        }
        """;

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 13, 21, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public Func<string, IReadOnlyList<string>, ProcessResult> Handler { get; set; } = Default;
        public List<(string File, IReadOnlyList<string> Args)> Calls { get; } = new();

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            lock (Calls) Calls.Add((fileName, arguments));
            return Task.FromResult(Handler(fileName, arguments));
        }

        public static ProcessResult Default(string file, IReadOnlyList<string> args)
        {
            if (args.Contains("-version"))
            {
                var tool = file.Contains("ffprobe") ? "ffprobe" : "ffmpeg";
                return new ProcessResult(0, $"{tool} version 7.1-test Copyright (c) 2000-2026 the FFmpeg developers\nbuilt with gcc\n", "", false);
            }
            return new ProcessResult(0, FullProbeJson, "", false);
        }
    }

    private sealed class World : IDisposable
    {
        public string ConfigDir { get; } = Path.Combine(Path.GetTempPath(), "onearr-probe-" + Guid.NewGuid().ToString("N"));
        public IDbContextFactory<OneArrDbContext> Db { get; }
        private readonly Microsoft.Data.Sqlite.SqliteConnection _keepalive;
        public SettingsStore Settings { get; }
        public FakeRunner Runner { get; } = new();
        public FakeTime Time { get; } = new();
        public FakeHandler Http { get; set; } = new(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        public World()
        {
            Directory.CreateDirectory(ConfigDir);
            var created = TestDb.Create();
            Db = created.Factory;
            _keepalive = created.Keepalive;
            Settings = new SettingsStore(Db);
        }

        public FfmpegToolsService Tools(string os = "linux", string arch = "x64", string pathEnv = "") =>
            new(Settings, Runner, new FakeFactory(Http), Time,
                NullLogger<FfmpegToolsService>.Instance, ConfigDir, os, arch, pathEnv);

        public MediaProbeService Probe(FfmpegToolsService tools) =>
            new(Db, tools, Runner, Time, NullLogger<MediaProbeService>.Instance);

        /// <summary>A folder holding empty ffmpeg/ffprobe files; the fake runner answers -version for them.</summary>
        public string ToolFolder(string name, bool windows = false)
        {
            var folder = Path.Combine(ConfigDir, name);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, windows ? "ffmpeg.exe" : "ffmpeg"), "fake");
            File.WriteAllText(Path.Combine(folder, windows ? "ffprobe.exe" : "ffprobe"), "fake");
            return folder;
        }

        public async Task<MediaFile> SeedFileAsync(string path, MediaFileStatus status = MediaFileStatus.Present,
            DateTimeOffset? probedAt = null, string? probeError = null)
        {
            await using var db = await Db.CreateDbContextAsync();
            var row = new MediaFile
            {
                Path = path, PathKey = path.ToLowerInvariant(), SizeBytes = 1234, Status = status,
                MatchMethod = "scan", ProbedAtUtc = probedAt, ProbeError = probeError,
            };
            db.MediaFiles.Add(row);
            await db.SaveChangesAsync();
            return row;
        }

        public async Task<MediaFile> ReloadAsync(int id)
        {
            await using var db = await Db.CreateDbContextAsync();
            return await db.MediaFiles.AsNoTracking().FirstAsync(f => f.Id == id);
        }

        public void Dispose()
        {
            _keepalive.Dispose();
            try { Directory.Delete(ConfigDir, recursive: true); } catch (IOException) { /* temp */ }
        }
    }

    // ---------- ffprobe parsing ----------

    [Fact]
    public void Parser_reads_video_audio_subtitles_and_format()
    {
        var result = FfprobeParser.Parse(FullProbeJson);
        Assert.Equal("hevc", result.VideoCodec);
        Assert.Equal(3840, result.VideoWidth);
        Assert.Equal(2160, result.VideoHeight);
        Assert.Equal(20_000_000, result.BitrateBps);
        Assert.Equal(5400.5, result.DurationSeconds);
        Assert.Equal("matroska", result.Container);
        Assert.Equal(2, result.AudioTracks.Count);
        Assert.Equal(new AudioTrackInfo("aac", 2, "eng"), result.AudioTracks[0]);
        // "und" is the absence of a language tag, not a language.
        Assert.Equal(new AudioTrackInfo("ac3", 6, null), result.AudioTracks[1]);
        Assert.Equal(2, result.SubtitleTracks.Count);
        Assert.Equal(new SubtitleTrackInfo("subrip", "eng", false), result.SubtitleTracks[0]);
        Assert.Equal(new SubtitleTrackInfo("ass", "jpn", true), result.SubtitleTracks[1]);
    }

    [Fact]
    public void Parser_skips_cover_art_and_tolerates_missing_streams()
    {
        var result = FfprobeParser.Parse("""
            { "streams": [
                { "codec_name": "mjpeg", "codec_type": "video", "width": 500, "height": 500,
                  "disposition": { "attached_pic": 1 } },
                { "codec_name": "h264", "codec_type": "video", "width": 1920, "height": 1080 }
              ],
              "format": { "format_name": "mov,mp4" } }
            """);
        Assert.Equal("h264", result.VideoCodec);
        Assert.Equal(1920, result.VideoWidth);
        Assert.Equal("mov", result.Container);
        Assert.Null(result.DurationSeconds);
        Assert.Null(result.BitrateBps);
        Assert.Empty(result.AudioTracks);
        Assert.Empty(result.SubtitleTracks);
    }

    [Fact]
    public void Parser_rejects_corrupt_or_empty_output()
    {
        Assert.Throws<ProbeParseException>(() => FfprobeParser.Parse("not json at all"));
        Assert.Throws<ProbeParseException>(() => FfprobeParser.Parse("{}"));
        Assert.Throws<ProbeParseException>(() => FfprobeParser.Parse("""{ "streams": [], "format": {} }"""));
    }

    // ---------- detection ----------

    [Fact]
    public async Task Detection_prefers_settings_then_path_then_downloaded()
    {
        using var world = new World();
        var configured = world.ToolFolder("configured");
        var onPath = world.ToolFolder("onpath");
        var tools = world.Tools(pathEnv: onPath);
        Directory.CreateDirectory(tools.ToolsFolder);
        File.WriteAllText(Path.Combine(tools.ToolsFolder, "ffmpeg"), "fake");
        File.WriteAllText(Path.Combine(tools.ToolsFolder, "ffprobe"), "fake");

        await world.Settings.SetAsync(SettingKeys.FfmpegPath, configured);
        var status = await tools.GetStatusAsync(default);
        Assert.True(status.Ffmpeg.Found);
        Assert.Equal("settings", status.Ffmpeg.Source);
        Assert.Equal(Path.Combine(configured, "ffmpeg"), status.Ffmpeg.Path);
        Assert.Equal("ffmpeg version 7.1-test", status.Ffmpeg.Version);
        Assert.True(status.Ffprobe.Found);

        await world.Settings.SetAsync(SettingKeys.FfmpegPath, null);
        tools.InvalidateStatus();
        status = await tools.GetStatusAsync(default);
        Assert.Equal("PATH", status.Ffmpeg.Source);
        Assert.Equal(Path.Combine(onPath, "ffmpeg"), status.Ffmpeg.Path);

        var noPath = world.Tools(pathEnv: "");
        status = await noPath.GetStatusAsync(default);
        Assert.Equal("downloaded", status.Ffmpeg.Source);
        Assert.Equal(Path.Combine(tools.ToolsFolder, "ffmpeg"), status.Ffmpeg.Path);
    }

    [Fact]
    public async Task Detection_reports_not_found_and_broken_configured_copy()
    {
        using var world = new World();
        var tools = world.Tools();
        var status = await tools.GetStatusAsync(default);
        Assert.False(status.Ffmpeg.Found);
        Assert.Null(status.Ffmpeg.Path);
        Assert.True(status.DownloadSupported);

        // A configured copy that does not run is reported, not silently skipped for the PATH copy.
        var configured = world.ToolFolder("broken");
        var onPath = world.ToolFolder("onpath");
        await world.Settings.SetAsync(SettingKeys.FfmpegPath, configured);
        world.Runner.Handler = (file, args) => file.StartsWith(configured)
            ? new ProcessResult(1, "", "cannot execute", false)
            : FakeRunner.Default(file, args);
        var withPath = world.Tools(pathEnv: onPath);
        status = await withPath.GetStatusAsync(default);
        Assert.False(status.Ffmpeg.Found);
        Assert.Equal("settings", status.Ffmpeg.Source);
        Assert.Contains("exists but running it", status.Ffmpeg.Problem);
    }

    [Fact]
    public void Download_source_is_hardcoded_btbn_per_platform()
    {
        var win = FfmpegToolsService.SourceFor("windows", "x64");
        Assert.Equal("https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip", win!.ArchiveUrl);
        Assert.Equal(win.ArchiveUrl + ".sha256", win.ChecksumUrl);
        Assert.Equal("zip", win.ArchiveKind);
        var linux = FfmpegToolsService.SourceFor("linux", "arm64");
        Assert.EndsWith("ffmpeg-master-latest-linuxarm64-gpl.tar.xz", linux!.ArchiveUrl);
        Assert.Equal("tar.xz", linux.ArchiveKind);
        Assert.Null(FfmpegToolsService.SourceFor("macos", "arm64"));
        Assert.Null(FfmpegToolsService.SourceFor("windows", "x86"));
    }

    // ---------- download ----------

    private static byte[] ZipWith(params (string Name, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        return stream.ToArray();
    }

    private static FakeHandler ServingArchive(byte[] archive, string? checksumOverride = null)
    {
        var hash = checksumOverride ?? Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        return new FakeHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.EndsWith(".sha256"))
                return FakeHandler.Text($"{hash}  {Path.GetFileName(url[..^7])}\n", contentType: "text/plain");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
        });
    }

    [Fact]
    public async Task Download_installs_verified_zip_and_records_the_path()
    {
        using var world = new World();
        var archive = ZipWith(
            ("ffmpeg-master-latest-win64-gpl/bin/ffmpeg.exe", "ffmpeg-binary"),
            ("ffmpeg-master-latest-win64-gpl/bin/ffprobe.exe", "ffprobe-binary"),
            ("ffmpeg-master-latest-win64-gpl/LICENSE.txt", "license"));
        world.Http = ServingArchive(archive);
        var tools = world.Tools(os: "windows");

        var state = await tools.DownloadAsync(default);

        Assert.Equal("done", state.Phase);
        Assert.Equal("ffmpeg-binary", File.ReadAllText(Path.Combine(tools.ToolsFolder, "ffmpeg.exe")));
        Assert.Equal("ffprobe-binary", File.ReadAllText(Path.Combine(tools.ToolsFolder, "ffprobe.exe")));
        Assert.False(File.Exists(Path.Combine(tools.ToolsFolder, "LICENSE.txt")));
        Assert.Equal(tools.ToolsFolder, await world.Settings.GetAsync(SettingKeys.FfmpegPath));
        var status = await tools.GetStatusAsync(default);
        Assert.True(status.Ffmpeg.Found);
        Assert.Equal("settings", status.Ffmpeg.Source);
        // Only the hardcoded publisher URLs were requested, checksum first.
        Assert.All(world.Http.Requests, r => Assert.StartsWith(
            "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/", r.RequestUri!.ToString()));
        Assert.EndsWith(".sha256", world.Http.Requests[0].RequestUri!.ToString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(world.ConfigDir)
            .Where(p => Path.GetFileName(p).StartsWith(".ffmpeg-")));
    }

    [Fact]
    public async Task Download_checksum_mismatch_aborts_with_no_partial_install()
    {
        using var world = new World();
        var archive = ZipWith(
            ("ffmpeg-master-latest-win64-gpl/bin/ffmpeg.exe", "ffmpeg-binary"),
            ("ffmpeg-master-latest-win64-gpl/bin/ffprobe.exe", "ffprobe-binary"));
        world.Http = ServingArchive(archive, checksumOverride: new string('0', 64));
        var tools = world.Tools(os: "windows");

        var state = await tools.DownloadAsync(default);

        Assert.Equal("failed", state.Phase);
        Assert.Contains("checksum", state.Message);
        Assert.False(Directory.Exists(tools.ToolsFolder));
        Assert.Null(await world.Settings.GetAsync(SettingKeys.FfmpegPath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(world.ConfigDir));
    }

    [Fact]
    public async Task Download_rejects_zip_slip_entries()
    {
        using var world = new World();
        var archive = ZipWith(
            ("ffmpeg-master-latest-win64-gpl/bin/ffmpeg.exe", "ffmpeg-binary"),
            ("ffmpeg-master-latest-win64-gpl/bin/ffprobe.exe", "ffprobe-binary"),
            ("../evil.exe", "evil"));
        world.Http = ServingArchive(archive);
        var tools = world.Tools(os: "windows");

        var state = await tools.DownloadAsync(default);

        Assert.Equal("failed", state.Phase);
        Assert.Contains("unsafe entry", state.Message);
        Assert.False(Directory.Exists(tools.ToolsFolder));
        Assert.False(File.Exists(Path.Combine(world.ConfigDir, "evil.exe")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(world.ConfigDir)!, "evil.exe")));
    }

    [Fact]
    public async Task Download_linux_extracts_only_the_binaries_via_tar()
    {
        using var world = new World();
        var archive = Encoding.UTF8.GetBytes("not really xz; tar is faked");
        world.Http = ServingArchive(archive);
        world.Runner.Handler = (file, args) =>
        {
            if (file == "tar" && args.Contains("-tJf"))
                return new ProcessResult(0,
                    "ffmpeg-master-latest-linux64-gpl/bin/ffmpeg\nffmpeg-master-latest-linux64-gpl/bin/ffprobe\nffmpeg-master-latest-linux64-gpl/LICENSE.txt\n", "", false);
            if (file == "tar" && args.Contains("-xJf"))
            {
                var staging = args[Array.IndexOf(args.ToArray(), "-C") + 1];
                File.WriteAllText(Path.Combine(staging, "ffmpeg"), "ffmpeg-binary");
                File.WriteAllText(Path.Combine(staging, "ffprobe"), "ffprobe-binary");
                return new ProcessResult(0, "", "", false);
            }
            return FakeRunner.Default(file, args);
        };
        var tools = world.Tools(os: "linux");

        var state = await tools.DownloadAsync(default);

        Assert.Equal("done", state.Phase);
        Assert.Equal("ffmpeg-binary", File.ReadAllText(Path.Combine(tools.ToolsFolder, "ffmpeg")));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(Path.Combine(tools.ToolsFolder, "ffmpeg"));
            Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
        }
        var extract = world.Runner.Calls.Single(c => c.File == "tar" && c.Args.Contains("-xJf"));
        Assert.Contains("--strip-components=2", extract.Args);
        Assert.DoesNotContain(extract.Args, a => a.Contains("LICENSE"));
    }

    [Fact]
    public async Task Download_refuses_unsupported_platform()
    {
        using var world = new World();
        var tools = world.Tools(os: "macos", arch: "arm64");
        Assert.False(tools.TryStartDownload(out var error));
        Assert.Contains("macos/arm64", error);
        var status = await tools.GetStatusAsync(default);
        Assert.False(status.DownloadSupported);
        Assert.Contains("package manager", status.DownloadUnsupportedReason);
    }

    // ---------- probing ----------

    private async Task<(World World, MediaProbeService Probe)> ProbingWorldAsync()
    {
        var world = new World();
        var folder = world.ToolFolder("tools-bin");
        await world.Settings.SetAsync(SettingKeys.FfmpegPath, folder);
        return (world, world.Probe(world.Tools()));
    }

    [Fact]
    public async Task Backfill_probes_only_unprobed_present_files_and_records_failures()
    {
        var (world, probe) = await ProbingWorldAsync();
        using var _ = world;
        var good = await world.SeedFileAsync("/media/good.mkv");
        var corrupt = await world.SeedFileAsync("/media/corrupt.mkv");
        var already = await world.SeedFileAsync("/media/already.mkv",
            probedAt: world.Time.Now.AddDays(-1));
        var failedBefore = await world.SeedFileAsync("/media/failed-before.mkv",
            probedAt: world.Time.Now.AddDays(-1), probeError: "old failure");
        var missing = await world.SeedFileAsync("/media/missing.mkv", status: MediaFileStatus.Missing);
        world.Runner.Handler = (file, args) =>
            args.Contains("/media/corrupt.mkv")
                ? new ProcessResult(1, "", "Invalid data found when processing input\n", false)
                : FakeRunner.Default(file, args);

        var state = await probe.RunBackfillAsync(retryFailed: false, default);

        Assert.False(state.Running);
        Assert.Equal(2, state.Total);
        Assert.Equal(2, state.Done);
        Assert.Equal(1, state.Failed);

        var probed = await world.ReloadAsync(good.Id);
        Assert.Equal("hevc", probed.VideoCodec);
        Assert.Equal(3840, probed.VideoWidth);
        Assert.Equal("matroska", probed.Container);
        Assert.Contains("\"aac\"", probed.AudioTracksJson);
        Assert.Contains("\"forced\":true", probed.SubtitleTracksJson);
        Assert.Equal(world.Time.Now, probed.ProbedAtUtc);
        Assert.Null(probed.ProbeError);

        var failed = await world.ReloadAsync(corrupt.Id);
        Assert.Equal(world.Time.Now, failed.ProbedAtUtc);
        Assert.Contains("Invalid data", failed.ProbeError);
        Assert.Null(failed.VideoCodec);

        // Already-probed, previously-failed and missing rows are untouched by the default backfill.
        Assert.Equal(world.Time.Now.AddDays(-1), (await world.ReloadAsync(already.Id)).ProbedAtUtc);
        Assert.Equal("old failure", (await world.ReloadAsync(failedBefore.Id)).ProbeError);
        Assert.Null((await world.ReloadAsync(missing.Id)).ProbedAtUtc);
        Assert.DoesNotContain(world.Runner.Calls, c => c.Args.Contains("/media/failed-before.mkv"));
        Assert.DoesNotContain(world.Runner.Calls, c => c.Args.Contains("/media/missing.mkv"));

        var counts = await probe.GetCountsAsync(default);
        Assert.Equal(new ProbeCounts(Present: 4, Probed: 2, Unprobed: 0, Failed: 2), counts);
        var (failureCount, failures) = await probe.GetFailuresAsync(10, default);
        Assert.Equal(2, failureCount);
        Assert.Contains(failures, f => f.Path == "/media/corrupt.mkv");
    }

    [Fact]
    public async Task Backfill_retry_failed_reprobes_recorded_failures()
    {
        var (world, probe) = await ProbingWorldAsync();
        using var _ = world;
        var failedBefore = await world.SeedFileAsync("/media/failed-before.mkv",
            probedAt: world.Time.Now.AddDays(-1), probeError: "old failure");

        var state = await probe.RunBackfillAsync(retryFailed: true, default);

        Assert.Equal(1, state.Total);
        Assert.Equal(1, state.Done);
        Assert.Equal(0, state.Failed);
        var row = await world.ReloadAsync(failedBefore.Id);
        Assert.Null(row.ProbeError);
        Assert.Equal("hevc", row.VideoCodec);
    }

    [Fact]
    public async Task Without_ffprobe_files_stay_unprobed_not_failed()
    {
        using var world = new World();
        var probe = world.Probe(world.Tools());
        var row = await world.SeedFileAsync("/media/good.mkv");

        Assert.Equal(0, await probe.ProbeFilesAsync([row.Id], default));
        var (started, refusal) = await probe.TryStartBackfillAsync(false, default);
        Assert.False(started);
        Assert.Contains("ffprobe was not found", refusal);

        var reloaded = await world.ReloadAsync(row.Id);
        Assert.Null(reloaded.ProbedAtUtc);
        Assert.Null(reloaded.ProbeError);
    }

    [Fact]
    public async Task Queued_probe_runs_in_background_and_records_the_result()
    {
        var (world, probe) = await ProbingWorldAsync();
        using var _ = world;
        var row = await world.SeedFileAsync("/media/good.mkv");

        probe.QueueProbe([row.Id]);
        await probe.WhenQueueIdleAsync();

        Assert.Equal("hevc", (await world.ReloadAsync(row.Id)).VideoCodec);
    }

    [Fact]
    public void Size_change_clears_stale_probe_data()
    {
        var row = new MediaFile
        {
            SizeBytes = 100, VideoCodec = "h264", ProbedAtUtc = DateTimeOffset.UtcNow, ProbeError = null,
        };
        MediaProbeService.ClearIfSizeChanged(row, 100);
        Assert.Equal("h264", row.VideoCodec);
        MediaProbeService.ClearIfSizeChanged(row, 200);
        Assert.Null(row.VideoCodec);
        Assert.Null(row.ProbedAtUtc);
    }
}
