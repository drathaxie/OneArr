using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OneArr.Application;
using OneArr.Domain;
using OneArr.Infrastructure.Files;
using OneArr.Infrastructure.Library;
using OneArr.Infrastructure.Persistence;

namespace OneArr.Infrastructure.Services;

/// <summary>
/// Live seeding check shared by duplicate removal and the re-encoder: a file still in a
/// download client (seeding, paused-complete, or downloading) is never moved or replaced,
/// because either breaks the torrent. Extracted from DuplicateService unchanged so both
/// features judge seeding identically.
///
/// A file is blocked when a torrent's content path is the file itself or a folder containing
/// it. Only error/missingFiles states and absent torrents clear a file. When a client cannot
/// be reached (or reports paths that cannot be mapped to local paths), files under a known
/// download path (a job's content path, or the torrent root) are treated as seeding: unknown
/// means blocked, never assumed safe. Files with no download-path evidence are not blocked by
/// an unreachable client, and the report says which clients could not be checked.
/// </summary>
public sealed class SeedingCheck
{
    private readonly IDbContextFactory<OneArrDbContext> _db;
    private readonly SettingsStore _settings;
    private readonly IDownloadClient _client;
    private readonly ILogger _log;

    public SeedingCheck(IDbContextFactory<OneArrDbContext> db, SettingsStore settings,
        IDownloadClient client, ILogger log)
    {
        _db = db;
        _settings = settings;
        _client = client;
        _log = log;
    }

    /// <summary>Blocked reason per media file id (only blocked files appear), plus the report
    /// for the UI. Scoped to the given files: evidence and verdicts never leak to other files.</summary>
    public async Task<(IReadOnlyDictionary<int, string> Blocked, SeedingCheckDto Report)> CheckAsync(
        IReadOnlyList<(int MediaFileId, string Path)> files, CancellationToken ct)
    {
        var windows = OperatingSystem.IsWindows();
        var blocked = new Dictionary<int, string>();
        var unreachable = new List<string>();
        var warnings = new List<string>();
        var checkedClients = 0;
        var unknownRisk = false;
        var torrentRoot = await _settings.GetAsync(SettingKeys.TorrentRoot, ct);

        await using var db = await _db.CreateDbContextAsync(ct);
        var clients = await db.DownloadClients.AsNoTracking().Where(c => c.Enabled).ToListAsync(ct);
        var jobContentPaths = await db.DownloadJobs.AsNoTracking()
            .Where(j => !j.Blocklisted && j.ContentPath != null)
            .Select(j => j.ContentPath!).ToListAsync(ct);

        foreach (var client in clients)
        {
            var items = new List<DownloadClientItem>();
            try
            {
                foreach (var category in new[] { client.MovieCategory, client.TvCategory }.Distinct())
                    items.AddRange(await _client.ListAsync(client, category, ct));
                checkedClients++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                unreachable.Add(client.Name);
                unknownRisk = true;
                _log.LogWarning("Seeding check could not reach download client {Client}: {Message}",
                    client.Name, ex.Message);
                continue;
            }

            var mappingJson = await _settings.GetAsync(DownloadPathMapper.SettingsKey(client.Id), ct);
            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.ContentPath)) continue;
                if (item.State is "error" or "missingFiles") continue;
                var localPath = item.ContentPath;
                if (!string.IsNullOrWhiteSpace(mappingJson) && !string.IsNullOrWhiteSpace(torrentRoot))
                {
                    try
                    {
                        localPath = DownloadPathMapper.Map(
                            DownloadPathMapper.Read(mappingJson), item.ContentPath, torrentRoot);
                    }
                    catch (ArgumentException)
                    {
                        // The torrent exists and is active, but its files cannot be located
                        // locally. Same fail-closed treatment as an unreachable client.
                        unknownRisk = true;
                        var warning = $"{client.Name} reported a download path that could not be mapped to a local folder";
                        if (!warnings.Contains(warning)) warnings.Add(warning);
                        continue;
                    }
                }
                var contentKey = LibraryPaths.Key(localPath, windows);
                foreach (var (mediaFileId, path) in files)
                {
                    var fileKey = LibraryPaths.Key(path, windows);
                    if (fileKey != contentKey && !LibraryPaths.IsWithin(fileKey, contentKey, windows)) continue;
                    blocked.TryAdd(mediaFileId, item.State switch
                    {
                        "uploading" or "stalledUP" or "queuedUP" or "forcedUP" or "checkingUP" =>
                            $"Still seeding in {client.Name} ({item.State}) — never touched",
                        "pausedUP" or "stoppedUP" =>
                            $"Still in {client.Name} ({item.State}); moving it would break the torrent — remove the torrent first",
                        _ => $"Still downloading in {client.Name} ({item.State}) — never touched",
                    });
                }
            }
        }

        if (unknownRisk)
        {
            var evidenceKeys = jobContentPaths
                .Where(p => Path.IsPathFullyQualified(p))
                .Select(p => LibraryPaths.Key(p, windows)).ToList();
            if (!string.IsNullOrWhiteSpace(torrentRoot) && Path.IsPathFullyQualified(torrentRoot))
                evidenceKeys.Add(LibraryPaths.Key(torrentRoot, windows));
            foreach (var (mediaFileId, path) in files)
            {
                if (blocked.ContainsKey(mediaFileId)) continue;
                var fileKey = LibraryPaths.Key(path, windows);
                if (evidenceKeys.Any(k => fileKey == k || LibraryPaths.IsWithin(fileKey, k, windows)))
                    blocked[mediaFileId] =
                        "Seeding state unknown (a download client could not be checked) and this file is under a download path — treated as seeding";
            }
        }

        return (blocked, new SeedingCheckDto(checkedClients, unreachable, warnings));
    }
}
