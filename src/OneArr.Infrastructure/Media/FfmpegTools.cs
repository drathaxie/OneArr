using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using OneArr.Domain;
using OneArr.Infrastructure.Services;

namespace OneArr.Infrastructure.Media;

/// <summary>One tool (ffmpeg or ffprobe) as detection found it. Source is "settings", "PATH" or
/// "downloaded" (the app-managed tools folder). Problem is set when a candidate exists but does
/// not run, which is reported instead of silently falling through to another copy.</summary>
public sealed record ToolStatus(bool Found, string? Path, string? Version, string? Source, string? Problem);

/// <summary>Download progress for the Settings UI to poll. Phase is idle, downloading, verifying,
/// extracting, done or failed. A failed download leaves the previous install untouched.</summary>
public sealed record FfmpegDownloadState(string Phase, long BytesReceived, long? TotalBytes,
    string? Message, DateTimeOffset? StartedUtc, DateTimeOffset? FinishedUtc);

public sealed record FfmpegStatus(ToolStatus Ffmpeg, ToolStatus Ffprobe, string? ConfiguredPath,
    string ToolsFolder, bool DownloadSupported, string? DownloadUnsupportedReason,
    string DownloadSource, FfmpegDownloadState Download);

/// <summary>The one hardcoded download source for a platform. ArchiveKind is "zip" or "tar.xz".</summary>
public sealed record FfmpegDownloadSource(string ArchiveUrl, string ChecksumUrl, string ArchiveKind, string Description);

/// <summary>
/// ffmpeg/ffprobe detection and acquisition.
///
/// Detection order: the path configured in Settings, then PATH, then the app-managed tools
/// folder (config/tools/ffmpeg). The first candidate that exists wins and is verified by
/// running -version; a broken configured copy is reported, not silently skipped.
///
/// Download source: BtbN's FFmpeg-Builds GitHub releases for both Windows and Linux. One
/// publisher for both operating systems means one trust and verification path, the builds are
/// static (no DLL/shared-library hunting), and every archive has a publisher .sha256 sidecar
/// that is verified before anything is extracted. The alternatives are single-OS (gyan.dev
/// for Windows, johnvansickle for Linux), so using them would double that surface. The
/// "latest" rolling release is used because dated autobuild tags rotate; integrity comes
/// from the checksum, and the installed version is recorded from -version after install.
/// The GPL build is chosen over LGPL for its encoder coverage (libx265 and friends), which
/// the planned re-encoder needs. The URL is hardcoded per OS/arch and is never taken from
/// settings or user input.
///
/// Install is staged: download to a temp file, verify the checksum, extract only the two
/// binaries into a staging folder, verify both run, then swap them into the tools folder
/// (previous binaries are kept aside until the swap completes, and restored on failure).
/// Any failure removes the temp/staging files and leaves the previous state unchanged.
/// Linux archives are .tar.xz, which the BCL cannot decompress, so extraction goes through
/// the system tar with every entry name validated first; only the two validated binary
/// entries are extracted.
/// </summary>
public sealed class FfmpegToolsService
{
    public const string HttpClientName = "ffmpeg-download";
    private const long MaxArchiveBytes = 600L * 1024 * 1024;
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StatusCacheFor = TimeSpan.FromSeconds(5);

    private readonly SettingsStore _settings;
    private readonly IProcessRunner _runner;
    private readonly IHttpClientFactory _http;
    private readonly TimeProvider _time;
    private readonly ILogger<FfmpegToolsService> _log;
    private readonly string _configDir;
    private readonly string _os;
    private readonly string _arch;
    private readonly string? _pathEnvOverride;

    private readonly object _stateLock = new();
    private FfmpegDownloadState _download = new("idle", 0, null, null, null, null);
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private (DateTimeOffset At, FfmpegStatus Status)? _cachedStatus;

    public FfmpegToolsService(SettingsStore settings, IProcessRunner runner, IHttpClientFactory http,
        TimeProvider time, ILogger<FfmpegToolsService> log, string configDir,
        string? osOverride = null, string? archOverride = null, string? pathEnvOverride = null)
    {
        _settings = settings;
        _runner = runner;
        _http = http;
        _time = time;
        _log = log;
        _configDir = Path.GetFullPath(configDir);
        _os = osOverride ?? (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "other");
        _arch = archOverride ?? RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            var other => other.ToString().ToLowerInvariant(),
        };
        _pathEnvOverride = pathEnvOverride;
    }

    public string ToolsFolder => Path.Combine(_configDir, "tools", "ffmpeg");
    private bool Windows => _os == "windows";
    private string ExeName(string tool) => Windows ? tool + ".exe" : tool;

    /// <summary>The hardcoded BtbN asset for a platform, or null when no static build is offered
    /// for it (macOS, 32-bit, …): those installs point Settings at their own ffmpeg instead.</summary>
    public static FfmpegDownloadSource? SourceFor(string os, string arch)
    {
        var asset = (os, arch) switch
        {
            ("windows", "x64") => "ffmpeg-master-latest-win64-gpl.zip",
            ("windows", "arm64") => "ffmpeg-master-latest-winarm64-gpl.zip",
            ("linux", "x64") => "ffmpeg-master-latest-linux64-gpl.tar.xz",
            ("linux", "arm64") => "ffmpeg-master-latest-linuxarm64-gpl.tar.xz",
            _ => null,
        };
        if (asset is null) return null;
        var url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/" + asset;
        return new FfmpegDownloadSource(url, url + ".sha256",
            asset.EndsWith(".zip", StringComparison.Ordinal) ? "zip" : "tar.xz",
            "BtbN FFmpeg-Builds (github.com/BtbN/FFmpeg-Builds), static GPL build, SHA-256 verified");
    }

    private string UnsupportedReason =>
        $"No downloadable ffmpeg build is offered for {_os}/{_arch}. Install ffmpeg with your OS package manager, then set its folder in Settings.";

    public async Task<FfmpegStatus> GetStatusAsync(CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_cachedStatus is { } cached && _time.GetUtcNow() - cached.At < StatusCacheFor)
                return cached.Status with { Download = _download };
        }
        var configured = await _settings.GetAsync(SettingKeys.FfmpegPath, ct);
        var ffmpeg = await DetectAsync("ffmpeg", configured, ct);
        var ffprobe = await DetectAsync("ffprobe", configured, ct);
        var source = SourceFor(_os, _arch);
        var status = new FfmpegStatus(ffmpeg, ffprobe,
            string.IsNullOrWhiteSpace(configured) ? null : configured, ToolsFolder,
            source is not null, source is null ? UnsupportedReason : null,
            source?.Description ?? "BtbN FFmpeg-Builds (github.com/BtbN/FFmpeg-Builds)",
            DownloadState);
        lock (_stateLock) _cachedStatus = (_time.GetUtcNow(), status);
        return status;
    }

    /// <summary>Drops the cached detection result, e.g. after the configured path changes.</summary>
    public void InvalidateStatus()
    {
        lock (_stateLock) _cachedStatus = null;
    }

    /// <summary>Path of a runnable tool, or null. Probing uses this: no ffprobe means files stay
    /// unprobed (not failed), ready for the backfill once ffmpeg is installed.</summary>
    public async Task<string?> FindToolPathAsync(string tool, CancellationToken ct)
    {
        var status = await GetStatusAsync(ct);
        var found = tool == "ffmpeg" ? status.Ffmpeg : status.Ffprobe;
        return found.Found ? found.Path : null;
    }

    private async Task<ToolStatus> DetectAsync(string tool, string? configured, CancellationToken ct)
    {
        foreach (var (path, source) in Candidates(tool, configured))
        {
            if (!File.Exists(path)) continue;
            var version = await VersionAsync(path, tool, ct);
            return version is not null
                ? new ToolStatus(true, path, version, source, null)
                : new ToolStatus(false, path, null, source,
                    $"{path} exists but running it with -version failed. Fix or remove it, or point Settings at a working copy.");
        }
        return new ToolStatus(false, null, null, null, null);
    }

    private IEnumerable<(string Path, string Source)> Candidates(string tool, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            // The setting may name the folder or the ffmpeg binary itself; ffprobe is its sibling.
            if (File.Exists(configured) && tool == "ffmpeg") yield return (configured, "settings");
            else
            {
                var folder = Directory.Exists(configured) ? configured : Path.GetDirectoryName(configured);
                if (!string.IsNullOrEmpty(folder)) yield return (Path.Combine(folder, ExeName(tool)), "settings");
            }
        }
        var pathEnv = _pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate;
            try { candidate = Path.Combine(entry.Trim('"'), ExeName(tool)); }
            catch (ArgumentException) { continue; }
            yield return (candidate, "PATH");
        }
        yield return (Path.Combine(ToolsFolder, ExeName(tool)), "downloaded");
    }

    private async Task<string?> VersionAsync(string path, string tool, CancellationToken ct)
    {
        var result = await _runner.RunAsync(path, ["-version"], VersionTimeout, ct);
        if (!result.Success) return null;
        var firstLine = result.StdOut.Split('\n')[0].Trim();
        // "ffmpeg version n7.1-… Copyright (c) …" -> "ffmpeg version n7.1-…"
        var copyright = firstLine.IndexOf(" Copyright", StringComparison.Ordinal);
        if (copyright > 0) firstLine = firstLine[..copyright];
        return firstLine.StartsWith(tool + " version", StringComparison.OrdinalIgnoreCase) ? firstLine : null;
    }

    public FfmpegDownloadState DownloadState
    {
        get { lock (_stateLock) return _download; }
    }

    private void SetDownload(FfmpegDownloadState state)
    {
        lock (_stateLock) _download = state;
    }

    /// <summary>Starts the download in the background for the UI to poll. False with a reason when
    /// the platform is unsupported or a download is already running.</summary>
    public bool TryStartDownload(out string? error)
    {
        if (SourceFor(_os, _arch) is null) { error = UnsupportedReason; return false; }
        if (!_downloadGate.Wait(0)) { error = "An ffmpeg download is already running."; return false; }
        error = null;
        _ = Task.Run(async () =>
        {
            try { await DownloadCoreAsync(CancellationToken.None); }
            finally { _downloadGate.Release(); }
        });
        return true;
    }

    /// <summary>The download itself, awaitable for tests. Never throws for a download failure:
    /// the returned state carries the clean error and nothing partial is installed.</summary>
    public async Task<FfmpegDownloadState> DownloadAsync(CancellationToken ct)
    {
        if (!await _downloadGate.WaitAsync(0, ct))
            throw new InvalidOperationException("An ffmpeg download is already running.");
        try { return await DownloadCoreAsync(ct); }
        finally { _downloadGate.Release(); }
    }

    private async Task<FfmpegDownloadState> DownloadCoreAsync(CancellationToken ct)
    {
        var started = _time.GetUtcNow();
        var source = SourceFor(_os, _arch);
        if (source is null)
        {
            var unsupported = new FfmpegDownloadState("failed", 0, null, UnsupportedReason, started, _time.GetUtcNow());
            SetDownload(unsupported);
            return unsupported;
        }

        // The named HttpClient has no timeout of its own (the archive is ~100 MB); this bounds the whole attempt.
        var callerCt = ct;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        ct = timeout.Token;
        var stamp = Guid.NewGuid().ToString("N");
        var tempArchive = Path.Combine(_configDir, ".ffmpeg-download-" + stamp + (source.ArchiveKind == "zip" ? ".zip" : ".tar.xz"));
        var staging = Path.Combine(_configDir, ".ffmpeg-staging-" + stamp);
        var toolsExisted = Directory.Exists(ToolsFolder);
        try
        {
            Directory.CreateDirectory(_configDir);
            SetDownload(new FfmpegDownloadState("downloading", 0, null, "Downloading checksum…", started, null));
            var expectedHash = await DownloadChecksumAsync(source, ct);

            SetDownload(new FfmpegDownloadState("downloading", 0, null, "Downloading ffmpeg…", started, null));
            await DownloadArchiveAsync(source, tempArchive, started, ct);

            SetDownload(DownloadState with { Phase = "verifying", Message = "Verifying SHA-256 checksum…" });
            var actualHash = await Sha256HexAsync(tempArchive, ct);
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "The downloaded archive does not match the publisher's SHA-256 checksum, so it was discarded. Nothing was installed.");

            SetDownload(DownloadState with { Phase = "extracting", Message = "Extracting ffmpeg and ffprobe…" });
            Directory.CreateDirectory(staging);
            if (source.ArchiveKind == "zip") ExtractZip(tempArchive, staging);
            else await ExtractTarXzAsync(tempArchive, staging, ct);

            foreach (var tool in new[] { "ffmpeg", "ffprobe" })
            {
                var staged = Path.Combine(staging, ExeName(tool));
                if (!File.Exists(staged) || new FileInfo(staged).LinkTarget is not null)
                    throw new InvalidOperationException($"The archive did not contain a usable {ExeName(tool)}. Nothing was installed.");
                if (!Windows)
                    File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                if (await VersionAsync(staged, tool, ct) is null)
                    throw new InvalidOperationException($"The downloaded {tool} did not run (-version failed), so it was discarded. Nothing was installed.");
            }

            InstallStaged(staging);
            try
            {
                await _settings.SetAsync(SettingKeys.FfmpegPath, ToolsFolder, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The verified binaries are installed; detection finds the tools folder even
                // without the recorded setting, so this must not report a failed install.
                _log.LogWarning(ex, "ffmpeg installed but recording its path in settings failed");
            }
            lock (_stateLock) _cachedStatus = null;
            var done = new FfmpegDownloadState("done", DownloadState.BytesReceived, DownloadState.TotalBytes,
                "ffmpeg and ffprobe installed to " + ToolsFolder, started, _time.GetUtcNow());
            SetDownload(done);
            _log.LogInformation("ffmpeg downloaded and installed to {ToolsFolder}", ToolsFolder);
            return done;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || timeout.IsCancellationRequested && !callerCt.IsCancellationRequested)
        {
            var failed = new FfmpegDownloadState("failed", DownloadState.BytesReceived, DownloadState.TotalBytes,
                CleanError(ex), started, _time.GetUtcNow());
            SetDownload(failed);
            _log.LogWarning("ffmpeg download failed: {Error}", failed.Message);
            return failed;
        }
        finally
        {
            TryDeleteFile(tempArchive);
            TryDeleteDirectory(staging);
            // A failed first install must not leave an empty tools folder behind.
            if (!toolsExisted && Directory.Exists(ToolsFolder) && !Directory.EnumerateFileSystemEntries(ToolsFolder).Any())
                TryDeleteDirectory(ToolsFolder);
        }
    }

    private async Task<string> DownloadChecksumAsync(FfmpegDownloadSource source, CancellationToken ct)
    {
        using var client = _http.CreateClient(HttpClientName);
        using var response = await client.GetAsync(source.ChecksumUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Could not download the publisher checksum (HTTP {(int)response.StatusCode}), so the archive cannot be verified. Nothing was installed.");
        var text = await response.Content.ReadAsStringAsync(ct);
        if (text.Length > 64 * 1024) throw new InvalidOperationException("The publisher checksum file was unexpectedly large. Nothing was installed.");
        foreach (var token in text.Split([' ', '\t', '\r', '\n', '*'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length == 64 && token.All(Uri.IsHexDigit)) return token;
        }
        throw new InvalidOperationException("The publisher checksum file did not contain a SHA-256 hash. Nothing was installed.");
    }

    private async Task DownloadArchiveAsync(FfmpegDownloadSource source, string destination, DateTimeOffset started, CancellationToken ct)
    {
        using var client = _http.CreateClient(HttpClientName);
        using var response = await client.GetAsync(source.ArchiveUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"The ffmpeg download failed (HTTP {(int)response.StatusCode}). Nothing was installed.");
        var total = response.Content.Headers.ContentLength;
        if (total is > MaxArchiveBytes)
            throw new InvalidOperationException("The ffmpeg archive is larger than expected, so the download was stopped. Nothing was installed.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[128 * 1024];
        long received = 0;
        var lastReported = 0L;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            received += read;
            if (received > MaxArchiveBytes)
                throw new InvalidOperationException("The ffmpeg archive is larger than expected, so the download was stopped. Nothing was installed.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            if (received - lastReported >= 256 * 1024)
            {
                lastReported = received;
                SetDownload(new FfmpegDownloadState("downloading", received, total, "Downloading ffmpeg…", started, null));
            }
        }
        SetDownload(new FfmpegDownloadState("downloading", received, total, "Downloading ffmpeg…", started, null));
    }

    private static async Task<string> Sha256HexAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash);
    }

    /// <summary>Rejects an archive entry that could escape the extraction folder (zip-slip):
    /// absolute paths, drive letters, and any ".." segment. Applied to every entry, not just
    /// the two extracted, so a hostile archive is refused whole.</summary>
    internal static void RequireSafeEntryName(string entryName)
    {
        var normalized = entryName.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':') ||
            normalized.Split('/').Any(segment => segment == ".."))
            throw new InvalidOperationException(
                $"The archive contains an unsafe entry ({entryName}), so it was discarded. Nothing was installed.");
    }

    private void ExtractZip(string archive, string staging)
    {
        using var zip = ZipFile.OpenRead(archive);
        var wanted = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            RequireSafeEntryName(entry.FullName);
            // Symlink entries (unix file type in the external attributes) are refused whole.
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidOperationException("The archive contains a symbolic link entry, so it was discarded. Nothing was installed.");
            var name = Path.GetFileName(entry.FullName.Replace('\\', '/'));
            if (name.Equals(ExeName("ffmpeg"), StringComparison.OrdinalIgnoreCase) ||
                name.Equals(ExeName("ffprobe"), StringComparison.OrdinalIgnoreCase))
            {
                if (!wanted.TryAdd(name, entry))
                    throw new InvalidOperationException($"The archive contains more than one {name}. Nothing was installed.");
            }
        }
        foreach (var tool in new[] { "ffmpeg", "ffprobe" })
        {
            if (!wanted.TryGetValue(ExeName(tool), out var entry))
                throw new InvalidOperationException($"The archive did not contain {ExeName(tool)}. Nothing was installed.");
            // Extracted under our own name in staging, never under the entry's path.
            using var input = entry.Open();
            using var output = new FileStream(Path.Combine(staging, ExeName(tool)), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }
    }

    private async Task ExtractTarXzAsync(string archive, string staging, CancellationToken ct)
    {
        var list = await _runner.RunAsync("tar", ["-tJf", archive], TimeSpan.FromMinutes(2), ct);
        if (!list.Success)
            throw new InvalidOperationException(
                "Could not read the downloaded archive with the system tar (is xz support installed?). Nothing was installed.");
        var entries = list.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries) RequireSafeEntryName(entry);

        string? Find(string tool) => entries.FirstOrDefault(e =>
        {
            var normalized = e.Replace('\\', '/').TrimStart('.', '/');
            return normalized == ExeName(tool) || normalized.EndsWith("/bin/" + ExeName(tool), StringComparison.Ordinal);
        });
        var ffmpegEntry = Find("ffmpeg") ?? throw new InvalidOperationException("The archive did not contain ffmpeg. Nothing was installed.");
        var ffprobeEntry = Find("ffprobe") ?? throw new InvalidOperationException("The archive did not contain ffprobe. Nothing was installed.");
        var depth = ffmpegEntry.Replace('\\', '/').TrimStart('.', '/').Split('/').Length;
        if (ffprobeEntry.Replace('\\', '/').TrimStart('.', '/').Split('/').Length != depth)
            throw new InvalidOperationException("The archive layout was unexpected. Nothing was installed.");

        // Only the two validated entries are extracted, flattened into staging.
        var extract = await _runner.RunAsync("tar",
            ["-xJf", archive, "-C", staging, $"--strip-components={depth - 1}", ffmpegEntry, ffprobeEntry],
            TimeSpan.FromMinutes(2), ct);
        if (!extract.Success)
            throw new InvalidOperationException("Extracting ffmpeg from the archive failed. Nothing was installed.");
    }

    /// <summary>Swaps the verified staged binaries into the tools folder. Existing binaries are
    /// moved aside first and restored if the swap fails part-way, so a failed install never
    /// leaves a half-updated pair.</summary>
    private void InstallStaged(string staging)
    {
        Directory.CreateDirectory(ToolsFolder);
        var backup = Path.Combine(_configDir, ".ffmpeg-previous-" + Guid.NewGuid().ToString("N"));
        var movedAside = new List<string>();
        var installed = new List<string>();
        try
        {
            foreach (var tool in new[] { "ffmpeg", "ffprobe" })
            {
                var target = Path.Combine(ToolsFolder, ExeName(tool));
                if (File.Exists(target))
                {
                    Directory.CreateDirectory(backup);
                    File.Move(target, Path.Combine(backup, ExeName(tool)));
                    movedAside.Add(tool);
                }
            }
            foreach (var tool in new[] { "ffmpeg", "ffprobe" })
            {
                File.Move(Path.Combine(staging, ExeName(tool)), Path.Combine(ToolsFolder, ExeName(tool)));
                installed.Add(tool);
            }
        }
        catch (Exception)
        {
            foreach (var tool in installed) TryDeleteFile(Path.Combine(ToolsFolder, ExeName(tool)));
            foreach (var tool in movedAside)
            {
                try { File.Move(Path.Combine(backup, ExeName(tool)), Path.Combine(ToolsFolder, ExeName(tool))); }
                catch (IOException) { /* best effort restore */ }
            }
            throw;
        }
        finally
        {
            TryDeleteDirectory(backup);
        }
    }

    private static string CleanError(Exception ex) => ex switch
    {
        InvalidOperationException => ex.Message,
        HttpRequestException => "The download could not reach github.com. Check the connection and try again. Nothing was installed.",
        TaskCanceledException => "The download timed out. Nothing was installed.",
        IOException => "Writing the download failed (" + ex.Message + "). Nothing was installed.",
        InvalidDataException => "The downloaded archive was damaged. Nothing was installed.",
        _ => "The ffmpeg download failed (" + ex.GetType().Name + ": " + ex.Message + "). Nothing was installed.",
    };

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { /* temp file */ }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (IOException) { /* staging */ }
    }
}
