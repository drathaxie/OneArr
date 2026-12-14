using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OneArr.Application;
using OneArr.Domain;
using OneArr.Infrastructure.Files;
using OneArr.Infrastructure.Persistence;
using OneArr.Infrastructure.Services;

namespace OneArr.Tests;

/// <summary>
/// Duplicate finder and quarantine. Everything runs in temp folders with a fake download
/// client: grouping (movie/episode, multi-episode protection), keep-best ranking (remux tie,
/// codec efficiency, unprobed fallback, starved bitrate), exact duplicates by sampled hash,
/// apply revalidation, last-copy and seeding refusals (including unknown seeding state),
/// quarantine move + undo, and the retention purge.
/// </summary>
public class DuplicateTests
{
    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 13, 21, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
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

    private sealed class World : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "onearr-dup-" + Guid.NewGuid().ToString("N"));
        public string Library => Path.Combine(Root, "library");
        public string Recycle => Path.Combine(Root, "recycle");
        public string Torrents => Path.Combine(Root, "torrents");
        public IDbContextFactory<OneArrDbContext> Db { get; }
        private readonly Microsoft.Data.Sqlite.SqliteConnection _keepalive;
        public SettingsStore Settings { get; }
        public FakeTime Time { get; } = new();
        public FakeDownloadClient Client { get; } = new();
        public DuplicateService Service { get; }
        private int _profileId;

        public World()
        {
            Directory.CreateDirectory(Library);
            Directory.CreateDirectory(Recycle);
            Directory.CreateDirectory(Torrents);
            var created = TestDb.Create();
            Db = created.Factory;
            _keepalive = created.Keepalive;
            Settings = new SettingsStore(Db);
            Service = new DuplicateService(Db, Settings, Client, Time, NullLogger<DuplicateService>.Instance);
        }

        public async Task UseRecycleBinAsync() => await Settings.SetAsync(SettingKeys.RecycleBin, Recycle);

        private async Task<int> ProfileIdAsync(OneArrDbContext db)
        {
            if (_profileId != 0) return _profileId;
            var profile = new QualityProfile { Name = "HD-1080p" };
            db.QualityProfiles.Add(profile);
            await db.SaveChangesAsync();
            return _profileId = profile.Id;
        }

        public async Task<MediaItem> AddMovieAsync(string title = "Dune", int year = 2021)
        {
            await using var db = await Db.CreateDbContextAsync();
            var item = new MediaItem
            {
                MediaType = MediaType.Movie, ProviderId = Guid.NewGuid().ToString("N"),
                Title = title, Year = year, QualityProfileId = await ProfileIdAsync(db),
                RootFolder = Library, HasFile = true,
            };
            db.MediaItems.Add(item);
            await db.SaveChangesAsync();
            return item;
        }

        public async Task<(MediaItem Series, List<Episode> Episodes)> AddSeriesAsync(int episodeCount, string title = "Show")
        {
            await using var db = await Db.CreateDbContextAsync();
            var item = new MediaItem
            {
                MediaType = MediaType.Series, ProviderId = Guid.NewGuid().ToString("N"),
                Title = title, QualityProfileId = await ProfileIdAsync(db),
                RootFolder = Library, HasFile = true,
            };
            db.MediaItems.Add(item);
            await db.SaveChangesAsync();
            var episodes = new List<Episode>();
            for (var i = 1; i <= episodeCount; i++)
            {
                var ep = new Episode
                {
                    MediaItemId = item.Id, SeasonNumber = 1, EpisodeNumber = i,
                    ProviderId = Guid.NewGuid().ToString("N"), Title = $"Episode {i}", HasFile = true,
                };
                db.Episodes.Add(ep);
                episodes.Add(ep);
            }
            await db.SaveChangesAsync();
            return (item, episodes);
        }

        /// <summary>Writes a real file of the given size and links it. SizeBytes matches disk, as apply requires.</summary>
        public async Task<MediaFile> AddFileAsync(string relativePath, int size, int? mediaItemId = null,
            IEnumerable<int>? episodeIds = null, Action<MediaFile>? tweak = null, byte fill = (byte)'x')
        {
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, Enumerable.Repeat(fill, size).ToArray());
            await using var db = await Db.CreateDbContextAsync();
            var row = new MediaFile
            {
                Path = path, PathKey = path, SizeBytes = size, Status = MediaFileStatus.Present,
                MediaItemId = mediaItemId, MatchMethod = "scan",
            };
            tweak?.Invoke(row);
            db.MediaFiles.Add(row);
            await db.SaveChangesAsync();
            foreach (var episodeId in episodeIds ?? [])
                db.MediaFileEpisodes.Add(new MediaFileEpisode { MediaFileId = row.Id, EpisodeId = episodeId });
            await db.SaveChangesAsync();
            return row;
        }

        public async Task AddClientAsync(string name = "qbit")
        {
            await using var db = await Db.CreateDbContextAsync();
            db.DownloadClients.Add(new DownloadClientConfig
            {
                Name = name, BaseUrl = "http://localhost:8080", Enabled = true,
                MovieCategory = "onearr-movies", TvCategory = "onearr-tv",
            });
            await db.SaveChangesAsync();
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

    private static RemovalRequest Remove(DuplicateFileDto f) => new(f.MediaFileId, f.Path, f.SizeBytes);

    // ---------- grouping and preview ----------

    [Fact]
    public async Task Preview_groups_movie_duplicates_recommends_best_and_totals_reclaimable()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        var movie = await world.AddMovieAsync();
        var best = await world.AddFileAsync("library/Dune.2021.2160p.BluRay.x265.mkv", 4000, movie.Id, tweak: f =>
        {
            f.Resolution = 2160; f.Source = "bluray"; f.VideoCodec = "hevc";
            f.VideoWidth = 3840; f.VideoHeight = 2160; f.ProbedAtUtc = world.Time.Now;
        });
        var worse = await world.AddFileAsync("library/Dune.2021.1080p.WEB-DL.x264.mkv", 1500, movie.Id, tweak: f =>
        {
            f.Resolution = 1080; f.Source = "webdl"; f.VideoCodec = "h264";
            f.VideoWidth = 1920; f.VideoHeight = 1080; f.ProbedAtUtc = world.Time.Now;
        });
        // A lone file for another movie is not a duplicate set.
        var other = await world.AddMovieAsync("Arrival", 2016);
        await world.AddFileAsync("library/Arrival.2016.1080p.mkv", 2000, other.Id);

        var preview = await world.Service.GetPreviewAsync();

        var set = Assert.Single(preview.Sets);
        Assert.Equal("movie", set.Kind);
        Assert.Equal("Dune", set.Title);
        Assert.Equal(1500, set.ReclaimableBytes);
        Assert.Equal(1500, preview.TotalReclaimableBytes);
        var keep = Assert.Single(set.Files, f => f.RecommendedKeep);
        Assert.Equal(best.Id, keep.MediaFileId);
        Assert.Contains("2160p hevc", keep.Summary);
        var remove = Assert.Single(set.Files, f => !f.RecommendedKeep);
        Assert.Equal(worse.Id, remove.MediaFileId);
        Assert.True(remove.Removable);
        Assert.Null(remove.BlockedReason);
    }

    [Fact]
    public async Task Preview_groups_episode_duplicates()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        var (series, episodes) = await world.AddSeriesAsync(2);
        await world.AddFileAsync("library/Show.S01E01.1080p.WEB-DL.mkv", 1000, series.Id, [episodes[0].Id],
            f => { f.Resolution = 1080; f.Source = "webdl"; });
        await world.AddFileAsync("library/Show.S01E01.720p.HDTV.mkv", 600, series.Id, [episodes[0].Id],
            f => { f.Resolution = 720; f.Source = "hdtv"; });
        await world.AddFileAsync("library/Show.S01E02.1080p.WEB-DL.mkv", 1000, series.Id, [episodes[1].Id],
            f => { f.Resolution = 1080; f.Source = "webdl"; });

        var preview = await world.Service.GetPreviewAsync();

        var set = Assert.Single(preview.Sets);
        Assert.Equal("episode", set.Kind);
        Assert.Equal(1, set.SeasonNumber);
        Assert.Equal(1, set.EpisodeNumber);
        Assert.Equal(600, preview.TotalReclaimableBytes);
    }

    // ---------- ranking ----------

    private static MediaFile Ranked(string path, long size, Action<MediaFile>? tweak = null)
    {
        var f = new MediaFile { Path = path, PathKey = path, SizeBytes = size };
        tweak?.Invoke(f);
        return f;
    }

    [Fact]
    public void Ranking_remux_tie_keeps_the_smaller_encode()
    {
        var remux = Ranked("/m/Movie.2160p.BluRay.REMUX.mkv", 40_000, f =>
        {
            f.Resolution = 2160; f.Source = "remux"; f.VideoCodec = "hevc";
            f.VideoWidth = 3840; f.VideoHeight = 2160; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        var encode = Ranked("/m/Movie.2160p.BluRay.x265.mkv", 8_000, f =>
        {
            f.Resolution = 2160; f.Source = "bluray"; f.VideoCodec = "hevc";
            f.VideoWidth = 3840; f.VideoHeight = 2160; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        Assert.True(DuplicateService.CompareKeep(encode, remux) < 0, "encode should rank first");
        Assert.True(DuplicateService.CompareKeep(remux, encode) > 0);
    }

    [Fact]
    public void Ranking_codec_efficiency_and_unprobed_filename_fallback()
    {
        var av1 = Ranked("/m/Movie.1080p.WEB-DL.AV1.mkv", 900, f =>
        {
            f.Resolution = 1080; f.Source = "webdl"; f.VideoCodec = "av1";
            f.VideoHeight = 1080; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        var hevcUnprobed = Ranked("/m/Movie.1080p.WEB-DL.x265.mkv", 1400, f =>
        {
            f.Resolution = 1080; f.Source = "webdl";
        });
        var h264 = Ranked("/m/Movie.1080p.WEB-DL.x264.mkv", 2000, f =>
        {
            f.Resolution = 1080; f.Source = "webdl"; f.VideoCodec = "h264";
            f.VideoHeight = 1080; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        Assert.True(DuplicateService.CompareKeep(av1, hevcUnprobed) < 0);
        // Filename codec still ranks an unprobed x265 above a probed h264.
        Assert.True(DuplicateService.CompareKeep(hevcUnprobed, h264) < 0);
        Assert.Contains("unprobed", DuplicateService.Summarize(hevcUnprobed));
        Assert.Contains("hevc", DuplicateService.Summarize(hevcUnprobed));
    }

    [Fact]
    public void Ranking_probed_height_beats_filename_and_cropped_buckets_by_width()
    {
        var lyingName = Ranked("/m/Movie.2160p.BluRay.mkv", 5000, f =>
        {
            f.Resolution = 2160; f.Source = "bluray"; f.VideoCodec = "h264";
            f.VideoWidth = 1920; f.VideoHeight = 1080; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        var honest = Ranked("/m/Movie.1080p.BluRay.x265.mkv", 3000, f =>
        {
            f.Resolution = 1080; f.Source = "bluray"; f.VideoCodec = "hevc";
            f.VideoWidth = 1920; f.VideoHeight = 800; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        Assert.Equal(1080, DuplicateService.ResolutionClass(lyingName));
        Assert.Equal(1080, DuplicateService.ResolutionClass(honest)); // 1920x800 crop is 1080 class
        Assert.True(DuplicateService.CompareKeep(honest, lyingName) < 0, "hevc wins inside the class");
    }

    [Fact]
    public void Ranking_revision_source_and_starved_bitrate()
    {
        var proper = Ranked("/m/Movie.1080p.BluRay.PROPER.mkv", 2000, f =>
        {
            f.Resolution = 1080; f.Source = "bluray"; f.Revision = 2; f.VideoCodec = "h264";
            f.VideoHeight = 1080; f.BitrateBps = 12_000_000; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        var plain = Ranked("/m/Movie.1080p.BluRay.mkv", 2100, f =>
        {
            f.Resolution = 1080; f.Source = "bluray"; f.Revision = 1; f.VideoCodec = "h264";
            f.VideoHeight = 1080; f.BitrateBps = 12_000_000; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        Assert.True(DuplicateService.CompareKeep(proper, plain) < 0, "PROPER revision wins");

        var starved = Ranked("/m/Movie.1080p.WEB-DL.x265.mkv", 3000, f =>
        {
            f.Resolution = 1080; f.Source = "webdl"; f.VideoCodec = "hevc";
            f.VideoHeight = 1080; f.BitrateBps = 800_000; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        var healthy = Ranked("/m/Movie.1080p.WEB-DL.x265-GRP.mkv", 2500, f =>
        {
            f.Resolution = 1080; f.Source = "webdl"; f.VideoCodec = "hevc";
            f.VideoHeight = 1080; f.BitrateBps = 6_000_000; f.ProbedAtUtc = DateTimeOffset.UtcNow;
        });
        Assert.True(DuplicateService.CompareKeep(healthy, starved) < 0,
            "starved bitrate loses despite the larger file");
    }

    // ---------- exact duplicates ----------

    [Fact]
    public void Sampled_hash_matches_identical_and_rejects_tail_difference()
    {
        var dir = Path.Combine(Path.GetTempPath(), "onearr-hash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bytes = new byte[300_000];
            new Random(42).NextBytes(bytes);
            var a = Path.Combine(dir, "a.mkv");
            var b = Path.Combine(dir, "b.mkv");
            var c = Path.Combine(dir, "c.mkv");
            File.WriteAllBytes(a, bytes);
            File.WriteAllBytes(b, bytes);
            bytes[^1] ^= 0xFF;
            File.WriteAllBytes(c, bytes);
            Assert.Equal(SampledHash.Compute(a), SampledHash.Compute(b));
            Assert.NotEqual(SampledHash.Compute(a), SampledHash.Compute(c));
            Assert.Null(SampledHash.Compute(Path.Combine(dir, "missing.mkv")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Exact_duplicates_flagged_and_hash_cached()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        var movie = await world.AddMovieAsync();
        var a = await world.AddFileAsync("library/Dune.2021.1080p.BluRay.mkv", 5000, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "bluray"; }, fill: (byte)'a');
        var b = await world.AddFileAsync("library/Dune (2021) [1080p].mkv", 5000, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "bluray"; }, fill: (byte)'a');
        var c = await world.AddFileAsync("library/Dune.2021.1080p.WEB-DL.mkv", 5000, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "webdl"; }, fill: (byte)'b');

        var preview = await world.Service.GetPreviewAsync();
        var set = Assert.Single(preview.Sets);
        Assert.True(set.HasExactDuplicates);
        var byId = set.Files.ToDictionary(f => f.MediaFileId);
        Assert.True(byId[a.Id].ExactDuplicate);
        Assert.True(byId[b.Id].ExactDuplicate);
        Assert.False(byId[c.Id].ExactDuplicate);

        // The hash is cached on the row, keyed by size + mtime.
        var reloaded = await world.ReloadFileAsync(a.Id);
        Assert.False(string.IsNullOrEmpty(reloaded.SampledHash));
        Assert.Equal(5000, reloaded.SampledHashSizeBytes);
        Assert.NotNull(reloaded.SampledHashMtimeTicks);
    }

    // ---------- multi-episode protection ----------

    [Fact]
    public async Task Multi_episode_file_is_protected_when_an_episode_would_lose_its_last_copy()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        var (series, episodes) = await world.AddSeriesAsync(2);
        var multi = await world.AddFileAsync("library/Show.S01E01E02.1080p.WEB-DL.mkv", 2000, series.Id,
            [episodes[0].Id, episodes[1].Id], f => { f.Resolution = 1080; f.Source = "webdl"; });
        var single = await world.AddFileAsync("library/Show.S01E01.720p.WEB-DL.mkv", 800, series.Id,
            [episodes[0].Id], f => { f.Resolution = 720; f.Source = "webdl"; });

        var preview = await world.Service.GetPreviewAsync();
        var set = Assert.Single(preview.Sets); // only E01 has a duplicate set; E02 has just the multi file
        var multiDto = set.Files.Single(f => f.MediaFileId == multi.Id);
        Assert.True(multiDto.CoversMultipleEpisodes);
        Assert.False(multiDto.Removable);
        Assert.Contains("last present copy of S01E02", multiDto.BlockedReason);
        Assert.True(set.Files.Single(f => f.MediaFileId == single.Id).Removable);

        // Even asked directly, apply refuses the multi-episode file and moves the single.
        var result = await world.Service.ApplyAsync(
            [new RemovalRequest(multi.Id, multi.Path, multi.SizeBytes),
             new RemovalRequest(single.Id, single.Path, single.SizeBytes)]);
        Assert.False(result.Results[0].Moved);
        Assert.True(result.Results[1].Moved);
        Assert.True(File.Exists(multi.Path));
    }

    [Fact]
    public async Task Batch_removal_never_takes_the_last_copy_of_an_episode()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        var (series, episodes) = await world.AddSeriesAsync(2);
        var multi = await world.AddFileAsync("library/Show.S01E01E02.1080p.mkv", 2000, series.Id,
            [episodes[0].Id, episodes[1].Id], f => { f.Resolution = 1080; f.Source = "webdl"; });
        var e1 = await world.AddFileAsync("library/Show.S01E01.1080p.mkv", 1000, series.Id,
            [episodes[0].Id], f => { f.Resolution = 1080; f.Source = "webdl"; });
        await world.AddFileAsync("library/Show.S01E02.1080p.mkv", 1000, series.Id,
            [episodes[1].Id], f => { f.Resolution = 1080; f.Source = "webdl"; });

        // Removing the E01 single first leaves E01 covered only by the multi file,
        // so the multi file must then be refused inside the same batch.
        var result = await world.Service.ApplyAsync(
            [new RemovalRequest(e1.Id, e1.Path, e1.SizeBytes),
             new RemovalRequest(multi.Id, multi.Path, multi.SizeBytes)]);
        Assert.True(result.Results[0].Moved);
        Assert.False(result.Results[1].Moved);
        Assert.Contains("last present copy", result.Results[1].Message);
        Assert.True(File.Exists(multi.Path));
    }

    // ---------- apply ----------

    [Fact]
    public async Task Apply_moves_to_quarantine_with_sidecars_and_updates_rows()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        var movie = await world.AddMovieAsync();
        await world.AddFileAsync("library/Dune.2021.2160p.BluRay.mkv", 4000, movie.Id,
            tweak: f => { f.Resolution = 2160; f.Source = "bluray"; });
        var worse = await world.AddFileAsync("library/Dune.2021.1080p.WEB-DL.mkv", 1500, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "webdl"; });
        var sidecar = Path.Combine(world.Library, "Dune.2021.1080p.WEB-DL.en.srt");
        await File.WriteAllTextAsync(sidecar, "subs");

        var preview = await world.Service.GetPreviewAsync();
        var dto = preview.Sets.Single().Files.Single(f => f.MediaFileId == worse.Id);
        var result = await world.Service.ApplyAsync([Remove(dto)]);

        var moved = Assert.Single(result.Results);
        Assert.True(moved.Moved, moved.Message);
        Assert.Equal(1500, result.ReclaimedBytes);
        Assert.False(File.Exists(worse.Path));
        Assert.False(File.Exists(sidecar));
        Assert.True(File.Exists(moved.QuarantinePath));
        Assert.StartsWith(world.Recycle, moved.QuarantinePath);

        var row = await world.ReloadFileAsync(worse.Id);
        Assert.Equal(MediaFileStatus.Quarantined, row.Status);
        Assert.Equal(worse.Path, row.Path); // original path kept for undo

        var quarantine = await world.Service.GetQuarantineAsync();
        var entry = Assert.Single(quarantine.Entries);
        Assert.Equal(worse.Path, entry.OriginalPath);
        Assert.Equal(1500, quarantine.TotalBytes);
        Assert.NotNull(entry.PurgeAfterUtc);

        await using var db = await world.Db.CreateDbContextAsync();
        Assert.True((await db.MediaItems.SingleAsync(m => m.Id == movie.Id)).HasFile);
        // The set is gone from the next preview.
        Assert.Empty((await world.Service.GetPreviewAsync()).Sets);
    }

    [Fact]
    public async Task Apply_skips_files_changed_since_preview()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        var movie = await world.AddMovieAsync();
        await world.AddFileAsync("library/Dune.2021.2160p.mkv", 4000, movie.Id,
            tweak: f => { f.Resolution = 2160; f.Source = "bluray"; });
        var worse = await world.AddFileAsync("library/Dune.2021.1080p.mkv", 1500, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "webdl"; });
        var preview = await world.Service.GetPreviewAsync();
        var dto = preview.Sets.Single().Files.Single(f => f.MediaFileId == worse.Id);

        // File grows after the preview: skipped, still in place.
        await File.AppendAllTextAsync(worse.Path, "more");
        var changed = await world.Service.ApplyAsync([Remove(dto)]);
        Assert.False(changed.Results.Single().Moved);
        Assert.Contains("changed since preview", changed.Results.Single().Message);
        Assert.True(File.Exists(worse.Path));

        // A request naming a different path than the row is refused too.
        var wrongPath = await world.Service.ApplyAsync(
            [new RemovalRequest(worse.Id, Path.Combine(world.Library, "elsewhere.mkv"), 1504)]);
        Assert.False(wrongPath.Results.Single().Moved);
        Assert.Contains("path changed", wrongPath.Results.Single().Message);
    }

    [Fact]
    public async Task Apply_never_removes_the_last_copy()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        var movie = await world.AddMovieAsync();
        var a = await world.AddFileAsync("library/Dune.2021.2160p.mkv", 4000, movie.Id,
            tweak: f => { f.Resolution = 2160; f.Source = "bluray"; });
        var b = await world.AddFileAsync("library/Dune.2021.1080p.mkv", 1500, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "webdl"; });

        // Both copies in one batch: the first moves, the second is then the last copy.
        var result = await world.Service.ApplyAsync(
            [new RemovalRequest(b.Id, b.Path, b.SizeBytes),
             new RemovalRequest(a.Id, a.Path, a.SizeBytes)]);
        Assert.True(result.Results[0].Moved);
        Assert.False(result.Results[1].Moved);
        Assert.True(File.Exists(a.Path));

        // And a lone file asked directly is refused as not-a-duplicate / last copy.
        var lone = await world.Service.ApplyAsync([new RemovalRequest(a.Id, a.Path, a.SizeBytes)]);
        Assert.False(lone.Results.Single().Moved);
        Assert.True(File.Exists(a.Path));
    }

    [Fact]
    public async Task No_recycle_bin_means_no_removal()
    {
        using var world = new World();
        var movie = await world.AddMovieAsync();
        await world.AddFileAsync("library/Dune.2021.2160p.mkv", 4000, movie.Id,
            tweak: f => { f.Resolution = 2160; f.Source = "bluray"; });
        var worse = await world.AddFileAsync("library/Dune.2021.1080p.mkv", 1500, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "webdl"; });

        var preview = await world.Service.GetPreviewAsync();
        Assert.NotNull(preview.Quarantine.Problem);
        Assert.Contains("recycle bin", preview.Quarantine.Problem);
        var dto = preview.Sets.Single().Files.Single(f => f.MediaFileId == worse.Id);
        Assert.False(dto.Removable);
        Assert.Equal(0, preview.TotalReclaimableBytes);

        var result = await world.Service.ApplyAsync([Remove(dto)]);
        Assert.False(result.Results.Single().Moved);
        Assert.True(File.Exists(worse.Path));
    }

    // ---------- seeding ----------

    [Fact]
    public async Task Seeding_files_are_never_touched()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        await world.AddClientAsync();
        var movie = await world.AddMovieAsync();
        await world.AddFileAsync("library/Dune.2021.2160p.mkv", 4000, movie.Id,
            tweak: f => { f.Resolution = 2160; f.Source = "bluray"; });
        var seeding = await world.AddFileAsync("torrents/Dune.2021.1080p/Dune.2021.1080p.mkv", 1500, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "webdl"; });
        world.Client.Handler = (_, _) =>
        [
            new DownloadClientItem("aa01", "Dune.2021.1080p", "uploading", 1,
                Path.GetDirectoryName(seeding.Path), "onearr-movies", 1500),
        ];

        var preview = await world.Service.GetPreviewAsync();
        var dto = preview.Sets.Single().Files.Single(f => f.MediaFileId == seeding.Id);
        Assert.False(dto.Removable);
        Assert.Contains("Still seeding", dto.BlockedReason);
        Assert.Equal(1, preview.Seeding.ClientsChecked);

        var result = await world.Service.ApplyAsync([Remove(dto)]);
        Assert.False(result.Results.Single().Moved);
        Assert.True(File.Exists(seeding.Path));
    }

    [Fact]
    public async Task Paused_complete_torrent_also_blocks_removal()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        await world.AddClientAsync();
        var movie = await world.AddMovieAsync();
        await world.AddFileAsync("library/Dune.2021.2160p.mkv", 4000, movie.Id,
            tweak: f => { f.Resolution = 2160; f.Source = "bluray"; });
        var paused = await world.AddFileAsync("torrents/Dune.2021.1080p.mkv", 1500, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "webdl"; });
        world.Client.Handler = (_, _) =>
            [new DownloadClientItem("aa02", "Dune", "pausedUP", 1, paused.Path, "onearr-movies", 1500)];

        var preview = await world.Service.GetPreviewAsync();
        var dto = preview.Sets.Single().Files.Single(f => f.MediaFileId == paused.Id);
        Assert.False(dto.Removable);
        Assert.Contains("pausedUP", dto.BlockedReason);
    }

    [Fact]
    public async Task Unknown_seeding_state_under_a_download_path_fails_closed()
    {
        using var world = new World();
        await world.UseRecycleBinAsync();
        await world.Settings.SetAsync(SettingKeys.TorrentRoot, world.Torrents);
        await world.AddClientAsync();
        world.Client.Handler = (_, _) => throw new InvalidOperationException("connection refused");
        var movie = await world.AddMovieAsync();
        await world.AddFileAsync("library/Dune.2021.2160p.mkv", 4000, movie.Id,
            tweak: f => { f.Resolution = 2160; f.Source = "bluray"; });
        var underTorrents = await world.AddFileAsync("torrents/Dune.2021.1080p.mkv", 1500, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "webdl"; });
        var inLibrary = await world.AddFileAsync("library/Dune.2021.720p.mkv", 700, movie.Id,
            tweak: f => { f.Resolution = 720; f.Source = "webdl"; });

        var preview = await world.Service.GetPreviewAsync();
        Assert.Equal(["qbit"], preview.Seeding.UnreachableClients);
        var files = preview.Sets.Single().Files.ToDictionary(f => f.MediaFileId);
        // Unknown + under a download path: treated as seeding.
        Assert.False(files[underTorrents.Id].Removable);
        Assert.Contains("treated as seeding", files[underTorrents.Id].BlockedReason);
        // No download-path evidence: removable, with the unreachable client reported above.
        Assert.True(files[inLibrary.Id].Removable);

        var result = await world.Service.ApplyAsync(
            [new RemovalRequest(underTorrents.Id, underTorrents.Path, underTorrents.SizeBytes)]);
        Assert.False(result.Results.Single().Moved);
        Assert.True(File.Exists(underTorrents.Path));
    }

    // ---------- undo and retention ----------

    private async Task<(World World, MediaFile Worse, QuarantineEntryDto Entry)> QuarantinedAsync()
    {
        var world = new World();
        await world.UseRecycleBinAsync();
        var movie = await world.AddMovieAsync();
        await world.AddFileAsync("library/Dune.2021.2160p.mkv", 4000, movie.Id,
            tweak: f => { f.Resolution = 2160; f.Source = "bluray"; });
        var worse = await world.AddFileAsync("library/Dune.2021.1080p.mkv", 1500, movie.Id,
            tweak: f => { f.Resolution = 1080; f.Source = "webdl"; });
        var result = await world.Service.ApplyAsync(
            [new RemovalRequest(worse.Id, worse.Path, worse.SizeBytes)]);
        Assert.True(result.Results.Single().Moved);
        var entry = (await world.Service.GetQuarantineAsync()).Entries.Single();
        return (world, worse, entry);
    }

    [Fact]
    public async Task Undo_moves_the_file_back_and_restores_status()
    {
        var (world, worse, entry) = await QuarantinedAsync();
        using var _ = world;

        await world.Service.UndoAsync(entry.Id);

        Assert.True(File.Exists(worse.Path));
        Assert.False(File.Exists(entry.QuarantinePath));
        Assert.Equal(MediaFileStatus.Present, (await world.ReloadFileAsync(worse.Id)).Status);
        Assert.Empty((await world.Service.GetQuarantineAsync()).Entries);
        // It is a duplicate again, so the set reappears.
        Assert.Single((await world.Service.GetPreviewAsync()).Sets);
    }

    [Fact]
    public async Task Undo_refuses_when_the_destination_is_occupied()
    {
        var (world, worse, entry) = await QuarantinedAsync();
        using var _ = world;
        await File.WriteAllTextAsync(worse.Path, "something else arrived");

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => world.Service.UndoAsync(entry.Id));
        Assert.Contains("already exists", ex.Message);
        Assert.True(File.Exists(entry.QuarantinePath));
        Assert.Equal("something else arrived", await File.ReadAllTextAsync(worse.Path));
    }

    [Fact]
    public async Task Retention_purge_deletes_only_past_the_window_and_can_be_disabled()
    {
        var (world, worse, entry) = await QuarantinedAsync();
        using var _ = world;

        // Inside the default 30-day window: nothing purged.
        var early = await world.Service.PurgeExpiredAsync();
        Assert.Equal(0, early.PurgedCount);
        Assert.True(File.Exists(entry.QuarantinePath));

        // Past the window: purged, logged, record kept as Purged.
        world.Time.Now = world.Time.Now.AddDays(31);
        var purged = await world.Service.PurgeExpiredAsync();
        Assert.Equal(1, purged.PurgedCount);
        Assert.Equal(1500, purged.PurgedBytes);
        Assert.False(File.Exists(entry.QuarantinePath));
        Assert.Empty((await world.Service.GetQuarantineAsync()).Entries);
        await using (var db = await world.Db.CreateDbContextAsync())
        {
            var record = await db.QuarantinedFiles.SingleAsync();
            Assert.Equal(QuarantineState.Purged, record.State);
            Assert.NotNull(record.ResolvedAtUtc);
        }

        // Retention 0 disables the purge entirely.
        var (world2, _, entry2) = await QuarantinedAsync();
        using var __ = world2;
        await world2.Service.SetRetentionDaysAsync(0);
        world2.Time.Now = world2.Time.Now.AddDays(365);
        var disabled = await world2.Service.PurgeExpiredAsync();
        Assert.Equal(0, disabled.PurgedCount);
        Assert.True(File.Exists(entry2.QuarantinePath));
        Assert.Null((await world2.Service.GetQuarantineAsync()).Entries.Single().PurgeAfterUtc);
    }

    [Fact]
    public async Task Retention_purge_skips_entries_outside_the_recycle_bin()
    {
        var (world, _, entry) = await QuarantinedAsync();
        using var _ = world;
        // The recycle bin setting moved after quarantine: the held file is no longer inside
        // the configured folder, so the purge must not delete it on a guess.
        var elsewhere = Path.Combine(world.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        await world.Settings.SetAsync(SettingKeys.RecycleBin, elsewhere);
        world.Time.Now = world.Time.Now.AddDays(31);

        var result = await world.Service.PurgeExpiredAsync();
        Assert.Equal(0, result.PurgedCount);
        Assert.True(File.Exists(entry.QuarantinePath));
        Assert.Single((await world.Service.GetQuarantineAsync()).Entries);
    }
}
