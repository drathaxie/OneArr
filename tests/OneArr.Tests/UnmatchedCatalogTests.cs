using Microsoft.EntityFrameworkCore;
using OneArr.Application;
using OneArr.Domain;
using OneArr.Infrastructure.Library;
using OneArr.Infrastructure.Services;
using Xunit;

namespace OneArr.Tests;

/// <summary>
/// Bulk catalog creation from unmatched files: grouping is exact, preselection is a reviewed
/// suggestion (exact, popular exact-title series, clear fuzzy), a TMDb id in the path is created
/// by id, and apply creates catalog entries plus a title-folder stamp — files are never touched
/// and nothing links until a scan preview and apply afterwards.
/// </summary>
public class UnmatchedCatalogTests
{
    private const string MovieRoot = "/media/movies";
    private const string TvRoot = "/media/tv";

    private static UnmatchedFile File(string path, MediaType type, string root, string? title, int? year, string? tmdb = null, string reason = "not in the catalog") =>
        new(path, type, reason, root, title, year, tmdb);

    private static MetadataSearchResult Candidate(string id, string title, int? year) => new(id, title, year, null, null);

    [Fact]
    public void Files_group_by_type_normalized_title_year_and_root()
    {
        var (groups, unidentifiable) = UnmatchedCatalogService.Group(
        [
            File("/media/movies/Dune (2021)/Dune.2160p.mkv", MediaType.Movie, MovieRoot, "Dune", 2021),
            File("/media/movies/Dune (2021)/Dune.720p.mkv", MediaType.Movie, MovieRoot, "dune", 2021),
            File("/media/movies/Dune (1984)/Dune.mkv", MediaType.Movie, MovieRoot, "Dune", 1984),
            File("/media/other/Dune (2021)/Dune.mkv", MediaType.Movie, "/media/other", "Dune", 2021),
            File("/media/tv/Show/Season 01/Show - S01E01.mkv", MediaType.Series, TvRoot, "Show", null),
            File("/media/tv/Show/Season 01/Show - S01E02.mkv", MediaType.Series, TvRoot, "Show", null),
        ]);

        Assert.Empty(unidentifiable);
        Assert.Equal(4, groups.Count);
        var dune2021 = groups.Single(g => g.Title == "Dune" && g.Year == 2021 && g.RootFolder == MovieRoot);
        Assert.Equal(2, dune2021.FileCount);
        Assert.Equal("/media/movies/Dune (2021)/Dune.2160p.mkv", dune2021.SamplePath);
        Assert.Equal(2, groups.Single(g => g.MediaType == MediaType.Series).FileCount);
    }

    [Fact]
    public void Files_with_no_parsed_title_are_unidentifiable_not_importable()
    {
        var (groups, unidentifiable) = UnmatchedCatalogService.Group(
        [
            File("/media/tv/Show/notes.mkv", MediaType.Series, TvRoot, null, null, reason: "No season and episode number (S01E01) in the file name"),
            File("/media/movies/sample.mkv", MediaType.Movie, MovieRoot, null, null, reason: "Looks like a sample file"),
            File("/media/movies/!!!.mkv", MediaType.Movie, MovieRoot, "!!!", null),
        ]);

        Assert.Empty(groups);
        Assert.Equal(3, unidentifiable.Count);
    }

    [Fact]
    public void Tmdb_id_files_group_by_id_even_when_folder_titles_differ()
    {
        var (groups, _) = UnmatchedCatalogService.Group(
        [
            File("/media/movies/Dune (2021) {tmdb-438631}/Dune.mkv", MediaType.Movie, MovieRoot, "Dune", 2021, "438631"),
            File("/media/movies/Dune Part One {tmdb-438631}/Dune.mkv", MediaType.Movie, MovieRoot, "Dune Part One", null, "438631"),
            File("/media/movies/Arrival (2016) {tmdb-329865}/Arrival.mkv", MediaType.Movie, MovieRoot, "Arrival", 2016, "329865"),
        ]);

        Assert.Equal(2, groups.Count);
        var dune = groups.Single(g => g.TmdbId == "438631");
        Assert.Equal(2, dune.FileCount);
        Assert.Equal("Dune", dune.Title);
    }

    [Fact]
    public void Matcher_surfaces_the_tmdb_id_that_is_not_in_the_catalog()
    {
        var movie = LibraryMatcher.Match(
            new CandidateFile("/media/movies/Dune (2021) {tmdb-438631}/Dune.mkv", "Dune (2021) {tmdb-438631}/Dune.mkv", 1000),
            MediaType.Movie, [], [], windows: false);
        Assert.Equal(MatchOutcome.Unmatched, movie.Outcome);
        Assert.Equal("438631", movie.TmdbId);
        Assert.Equal("Dune", movie.SuggestedTitle);
        Assert.Equal(2021, movie.SuggestedYear);

        var show = LibraryMatcher.Match(
            new CandidateFile("/media/tv/Show {tmdb-95396}/Season 01/Show - S01E01.mkv", "Show {tmdb-95396}/Season 01/Show - S01E01.mkv", 1000),
            MediaType.Series, [], [], windows: false);
        Assert.Equal(MatchOutcome.Unmatched, show.Outcome);
        Assert.Equal("95396", show.TmdbId);
        Assert.Equal("Show", show.SuggestedTitle);
    }

    [Fact]
    public void Exact_title_and_year_preselects_among_same_title_candidates()
    {
        var candidates = new[] { Candidate("841", "Dune", 1984), Candidate("438631", "Dune", 2021), Candidate("693134", "Dune: Part Two", 2024) };
        Assert.Equal("438631", UnmatchedCatalogService.Preselect(MediaType.Movie, "Dune", 2021, candidates));
        // Normalization: case, punctuation and diacritics do not block an exact match.
        Assert.Equal("1", UnmatchedCatalogService.Preselect(MediaType.Movie, "Amelie", 2001, [Candidate("1", "Amélie", 2001)]));
    }

    [Fact]
    public void Year_mismatch_never_preselects()
    {
        var candidates = new[] { Candidate("841", "Dune", 1984) };
        Assert.Null(UnmatchedCatalogService.Preselect(MediaType.Movie, "Dune", 2021, candidates));
        Assert.Null(UnmatchedCatalogService.Preselect(MediaType.Series, "Show", 2011, [Candidate("1", "Show", null)]));
    }

    [Fact]
    public void Multiple_exact_matches_preselect_only_the_popular_series_without_a_year()
    {
        var candidates = new[] { Candidate("1", "Dune", 2021), Candidate("2", "Dune", 2021) };
        Assert.Null(UnmatchedCatalogService.Preselect(MediaType.Movie, "Dune", 2021, candidates));
        // Show folders rarely carry a year; TMDb order is popularity order, and the operator
        // reviews the suggestion before anything is created.
        var series = new[] { Candidate("1", "The Witcher", 2019), Candidate("2", "The Witcher", 2001) };
        Assert.Equal("1", UnmatchedCatalogService.Preselect(MediaType.Series, "The Witcher", null, series));
        // With a parsed year, two exact matches that both fit the year stay unselected.
        var dated = new[] { Candidate("1", "Show", 2011), Candidate("2", "Show", 2011) };
        Assert.Null(UnmatchedCatalogService.Preselect(MediaType.Series, "Show", 2011, dated));
    }

    [Fact]
    public void Folder_typo_preselects_the_clear_fuzzy_match()
    {
        var candidates = new[]
        {
            Candidate("1", "Star Wars: Skeleton Crew", 2024),
            Candidate("2", "Star Wars: The Clone Wars", 2008),
        };
        Assert.Equal("1", UnmatchedCatalogService.Preselect(MediaType.Series, "Star Wars Skelton Crew", null, candidates));
        // The ampersand spelling of the same show is a small edit distance away.
        Assert.Equal("3", UnmatchedCatalogService.Preselect(MediaType.Series, "The Suite Life of Zack and Cody", 2005,
            [Candidate("3", "The Suite Life of Zack & Cody", 2005), Candidate("4", "The Suite Life on Deck", 2008)]));
    }

    [Fact]
    public void Short_folder_title_preselects_the_full_catalog_title_when_the_year_agrees()
    {
        var candidates = new[]
        {
            Candidate("1", "Birds of Prey (and the Fantabulous Emancipation of One Harley Quinn)", 2020),
            Candidate("2", "Birds of Prey: The Emancipation of Harley Quinn", 2019),
        };
        Assert.Equal("1", UnmatchedCatalogService.Preselect(MediaType.Movie, "Birds of Prey", 2020, candidates));
        // Wrong year: no preselection, however close the title.
        Assert.Null(UnmatchedCatalogService.Preselect(MediaType.Movie, "Birds of Prey", 1999, candidates));
    }

    [Fact]
    public void Two_close_fuzzy_candidates_stay_unselected()
    {
        var candidates = new[]
        {
            Candidate("1", "Star Wars: Skeleton Crew", 2024),
            Candidate("2", "Star Wars: Skeleton Crews", 2024),
        };
        Assert.Null(UnmatchedCatalogService.Preselect(MediaType.Series, "Star Wars Skelton Crew", null, candidates));
    }

    [Fact]
    public void Movie_without_a_year_never_preselects_but_a_single_exact_series_does()
    {
        Assert.Null(UnmatchedCatalogService.Preselect(MediaType.Movie, "Dune", null, [Candidate("438631", "Dune", 2021)]));
        Assert.Null(UnmatchedCatalogService.Preselect(MediaType.Movie, "Birds of Prey", null,
            [Candidate("1", "Birds of Prey (and the Fantabulous Emancipation of One Harley Quinn)", 2020)]));
        Assert.Equal("1", UnmatchedCatalogService.Preselect(MediaType.Series, "Show", null,
            [Candidate("1", "Show", 2011), Candidate("2", "Show Returns", 2020)]));
    }

    private sealed class BulkMeta : IMetadataProvider
    {
        public int Searches;
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(MediaType type, string query, CancellationToken ct)
        {
            Searches++;
            if (query == "Boom") throw new ExternalServiceException("TMDb search failed");
            IReadOnlyList<MetadataSearchResult> results = query switch
            {
                "Dune" => [Candidate("841", "Dune", 1984), Candidate("438631", "Dune", 2021)],
                "Show" => [Candidate("95396", "Show", 2011)],
                // Searching the typo'd folder title finds no Skeleton Crew; the file name does.
                "Star Wars Skelton Crew" => [Candidate("2", "Star Wars: The Clone Wars", 2008)],
                "Star Wars Skeleton Crew" => [Candidate("1", "Star Wars: Skeleton Crew", 2024)],
                _ => [Candidate("100", query, 2000)],
            };
            return Task.FromResult(results);
        }

        public Task<MetadataDetails> GetDetailsAsync(MediaType type, string providerId, CancellationToken ct) =>
            providerId switch
            {
                "438631" => Task.FromResult(new MetadataDetails(providerId, "Dune", 2021, null, null, null, null, 0)),
                "95396" => Task.FromResult(new MetadataDetails(providerId, "Show", 2011, null, null, null, null, 1)),
                "329865" => Task.FromResult(new MetadataDetails(providerId, "Arrival", 2016, null, null, null, null, 0)),
                _ => throw new ExternalServiceException($"TMDb {providerId} was not found"),
            };

        public Task<IReadOnlyList<SeasonInfo>> GetSeasonsAsync(string providerId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SeasonInfo>>(
                [new SeasonInfo(1, [new EpisodeInfo(1, "e1", "Pilot", new DateOnly(2011, 1, 1))])]);
    }

    private static async Task<TestWorld> WorldAsync()
    {
        var world = new TestWorld();
        await world.ConfigureAsync(automaticGrab: false);
        await using var db = world.Db.CreateDbContext();
        db.LibraryRoots.Add(new LibraryRoot { MediaType = MediaType.Movie, Path = MovieRoot, PathKey = LibraryPaths.Key(MovieRoot, false) });
        db.LibraryRoots.Add(new LibraryRoot { MediaType = MediaType.Series, Path = TvRoot, PathKey = LibraryPaths.Key(TvRoot, false) });
        await db.SaveChangesAsync();
        return world;
    }

    private static FakeLibraryFs OnlineFs()
    {
        var fs = new FakeLibraryFs();
        fs.RootStates[MovieRoot] = LibraryRootState.Accessible;
        fs.RootStates[TvRoot] = LibraryRootState.Accessible;
        return fs;
    }

    private static UnmatchedCatalogService Service(TestWorld world, FakeLibraryFs fs, BulkMeta meta, int reviewListLimit = LibraryReconciler.DefaultReviewListLimit) =>
        new(world.Db, new LibraryReconciler(world.Db, fs, world.Time, reviewListLimit), meta,
            new MediaService(world.Db, meta, world.Time), world.Settings);

    [Fact]
    public async Task Preview_groups_every_unmatched_file_past_the_review_list_cap_and_writes_nothing()
    {
        using var world = await WorldAsync();
        var fs = OnlineFs();
        foreach (var title in new[] { "Alpha", "Beta", "Gamma", "Delta", "Epsilon" })
            fs.Put(MovieRoot, $"{title} (2000)/{title}.mkv");
        fs.Put(TvRoot, "Show/notes.mkv");
        var meta = new BulkMeta();
        var service = Service(world, fs, meta, reviewListLimit: 2);

        var preview = await service.PreviewAsync(default);

        Assert.Equal(6, preview.UnmatchedFileCount);
        Assert.Equal(5, preview.Groups.Count);
        Assert.Equal(1, preview.UnidentifiableCount);
        Assert.Single(preview.UnidentifiableSamples);
        await using var db = world.Db.CreateDbContext();
        Assert.Empty(db.MediaItems);
        Assert.Empty(db.LibraryScanPlans);
    }

    [Fact]
    public async Task Preview_preselects_exact_matches_and_marks_a_failed_search_on_its_group_only()
    {
        using var world = await WorldAsync();
        var fs = OnlineFs();
        fs.Put(MovieRoot, "Dune (2021)/Dune.mkv");
        fs.Put(MovieRoot, "Boom (2001)/Boom.mkv");
        fs.Put(TvRoot, "Show/Season 01/Show - S01E01.mkv");
        var service = Service(world, fs, new BulkMeta());

        var preview = await service.PreviewAsync(default);

        var dune = preview.Groups.Single(g => g.Title == "Dune");
        Assert.Equal("438631", dune.PreselectedProviderId);
        Assert.Equal(2, dune.Candidates.Count);
        var boom = preview.Groups.Single(g => g.Title == "Boom");
        Assert.Equal("TMDb search failed", boom.Error);
        Assert.Empty(boom.Candidates);
        Assert.Null(boom.PreselectedProviderId);
        Assert.Equal("95396", preview.Groups.Single(g => g.MediaType == MediaType.Series).PreselectedProviderId);
    }

    [Fact]
    public async Task Preview_searches_the_sample_file_name_when_the_folder_title_finds_no_match()
    {
        using var world = await WorldAsync();
        var fs = OnlineFs();
        fs.Put(TvRoot, "Star Wars Skelton Crew/Star.Wars.Skeleton.Crew.S01E01.This.Could.Be.A.Real.Adventure.1080p.mkv");
        var meta = new BulkMeta();
        var service = Service(world, fs, meta);

        var preview = await service.PreviewAsync(default);

        var group = Assert.Single(preview.Groups);
        Assert.Equal("Star Wars Skelton Crew", group.Title);
        Assert.Equal("1", group.PreselectedProviderId);
        Assert.Contains(group.Candidates, c => c.ProviderId == "1");
        Assert.Equal(2, meta.Searches);
    }

    [Fact]
    public async Task Tmdb_id_groups_are_looked_up_by_id_without_a_title_search()
    {
        using var world = await WorldAsync();
        var fs = OnlineFs();
        fs.Put(MovieRoot, "Arrival (2016) {tmdb-329865}/Arrival.mkv");
        var meta = new BulkMeta();
        var service = Service(world, fs, meta);

        var preview = await service.PreviewAsync(default);

        var group = Assert.Single(preview.Groups);
        Assert.Equal("329865", group.TmdbId);
        Assert.Equal("329865", group.PreselectedProviderId);
        Assert.Equal("Arrival", Assert.Single(group.Candidates).Title);
        Assert.Equal(0, meta.Searches);
    }

    [Fact]
    public async Task Apply_creates_entries_with_defaults_and_collects_per_item_failures()
    {
        using var world = await WorldAsync();
        var fs = OnlineFs();
        var meta = new BulkMeta();
        var service = Service(world, fs, meta);
        // A per-type default profile wins over the first profile for movies.
        var defaultProfile = await world.AddProfileAsync();
        await world.Settings.SetAsync(SettingKeys.DefaultMovieProfile, defaultProfile.ToString());

        var result = await service.ApplyAsync(
        [
            new UnmatchedSelection(MediaType.Movie, "438631", MovieRoot),
            new UnmatchedSelection(MediaType.Movie, "438631", MovieRoot),
            new UnmatchedSelection(MediaType.Series, "95396", TvRoot),
            new UnmatchedSelection(MediaType.Movie, "999999", MovieRoot),
            new UnmatchedSelection(MediaType.Movie, "841", TvRoot),
        ], monitored: true, default);

        Assert.Equal(2, result.Added);
        Assert.Equal(0, result.Existing);
        Assert.Equal(2, result.Failed);
        Assert.Contains(result.Failures, f => f.ProviderId == "999999" && f.Reason.Contains("not found"));
        Assert.Contains(result.Failures, f => f.ProviderId == "841" && f.Reason.Contains("not an enabled movie library folder"));
        await using var db = world.Db.CreateDbContext();
        var dune = await db.MediaItems.SingleAsync(m => m.ProviderId == "438631");
        Assert.Equal(MovieRoot, dune.RootFolder);
        Assert.Equal(defaultProfile, dune.QualityProfileId);
        Assert.True(dune.Monitored);
        var show = await db.MediaItems.SingleAsync(m => m.ProviderId == "95396");
        Assert.Equal(world.ProfileId, show.QualityProfileId);
        Assert.True(await db.Seasons.AnyAsync(s => s.MediaItemId == show.Id && s.Monitored));
        // Catalog entries only: nothing is linked until a scan preview and apply afterwards.
        Assert.Empty(db.MediaFiles);
    }

    [Fact]
    public async Task Apply_counts_titles_already_in_the_catalog_as_existing()
    {
        using var world = await WorldAsync();
        var service = Service(world, OnlineFs(), new BulkMeta());
        var selections = new[] { new UnmatchedSelection(MediaType.Movie, "438631", MovieRoot) };

        var first = await service.ApplyAsync(selections, monitored: false, default);
        var second = await service.ApplyAsync(selections, monitored: false, default);

        Assert.Equal(1, first.Added);
        Assert.Equal(0, second.Added);
        Assert.Equal(1, second.Existing);
        Assert.Equal(["Dune"], second.ExistingTitles);
    }

    [Fact]
    public async Task Apply_stamps_the_title_folder_so_the_rescan_links_despite_the_folder_spelling()
    {
        using var world = await WorldAsync();
        var fs = OnlineFs();
        // Folder spelling differs from the catalog title; title matching alone would not link.
        fs.Put(MovieRoot, "Dune Part One (2021)/Dune.2160p.mkv");
        fs.Put(TvRoot, "Skelton Crew/Season 01/Skelton.Crew.S01E01.mkv");
        var service = Service(world, fs, new BulkMeta());

        var result = await service.ApplyAsync(
        [
            new UnmatchedSelection(MediaType.Movie, "438631", MovieRoot, "/media/movies/Dune Part One (2021)/Dune.2160p.mkv"),
            new UnmatchedSelection(MediaType.Series, "95396", TvRoot, "/media/tv/Skelton Crew/Season 01/Skelton.Crew.S01E01.mkv"),
        ], monitored: true, default);

        Assert.Equal(2, result.Added);
        await using var db = world.Db.CreateDbContext();
        var dune = await db.MediaItems.SingleAsync(m => m.ProviderId == "438631");
        Assert.Equal("/media/movies/Dune Part One (2021)", dune.LegacyPath);
        Assert.Equal("bulk-import", dune.LegacySource);
        var show = await db.MediaItems.SingleAsync(m => m.ProviderId == "95396");
        Assert.Equal("/media/tv/Skelton Crew", show.LegacyPath);

        var preview = await new LibraryReconciler(world.Db, fs, world.Time).PreviewAsync(default);
        Assert.Equal(2, preview.Plan.Links.Count);
        Assert.All(preview.Plan.Links, l => Assert.Equal("legacy-path", l.Method));
    }

    [Fact]
    public async Task Reapplying_stamps_an_entry_created_before_stamping_existed()
    {
        using var world = await WorldAsync();
        var service = Service(world, OnlineFs(), new BulkMeta());
        await service.ApplyAsync([new UnmatchedSelection(MediaType.Movie, "438631", MovieRoot)], monitored: false, default);

        var second = await service.ApplyAsync(
            [new UnmatchedSelection(MediaType.Movie, "438631", MovieRoot, "/media/movies/Dune (2021)/Dune.mkv")],
            monitored: false, default);

        Assert.Equal(1, second.Existing);
        await using var db = world.Db.CreateDbContext();
        var dune = await db.MediaItems.SingleAsync(m => m.ProviderId == "438631");
        Assert.Equal("/media/movies/Dune (2021)", dune.LegacyPath);
        Assert.Equal("bulk-import", dune.LegacySource);
    }

    [Fact]
    public async Task Root_level_and_outside_root_samples_stamp_nothing()
    {
        using var world = await WorldAsync();
        var service = Service(world, OnlineFs(), new BulkMeta());

        await service.ApplyAsync(
        [
            // File directly in the root: stamping the root would claim every file under it.
            new UnmatchedSelection(MediaType.Movie, "438631", MovieRoot, "/media/movies/Dune.2021.mkv"),
            new UnmatchedSelection(MediaType.Series, "95396", TvRoot, "/media/tv/Show.S01E01.mkv"),
        ], monitored: false, default);
        // A sample outside the selection root is ignored, not trusted.
        await service.ApplyAsync(
            [new UnmatchedSelection(MediaType.Movie, "329865", MovieRoot, "/elsewhere/Arrival (2016)/Arrival.mkv")],
            monitored: false, default);

        await using var db = world.Db.CreateDbContext();
        Assert.All(await db.MediaItems.ToListAsync(), m => Assert.Null(m.LegacyPath));
    }

    [Fact]
    public async Task Apply_without_any_quality_profile_fails_with_a_clear_error()
    {
        using var world = new TestWorld();
        var meta = new BulkMeta();
        var service = Service(world, OnlineFs(), meta);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(
            [new UnmatchedSelection(MediaType.Movie, "438631", MovieRoot)], monitored: true, default));
        Assert.Contains("quality profile", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
