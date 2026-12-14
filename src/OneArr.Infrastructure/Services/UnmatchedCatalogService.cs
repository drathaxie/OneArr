using Microsoft.EntityFrameworkCore;
using OneArr.Application;
using OneArr.Domain;
using OneArr.Infrastructure.Library;
using OneArr.Infrastructure.Persistence;

namespace OneArr.Infrastructure.Services;

/// <summary>One parsed title from unmatched files, with the TMDb candidates the operator can choose from.</summary>
public sealed record UnmatchedGroupPreview(
    MediaType MediaType,
    string? Title,
    int? Year,
    string RootFolder,
    int FileCount,
    string SamplePath,
    string? TmdbId,
    IReadOnlyList<MetadataSearchResult> Candidates,
    string? PreselectedProviderId,
    string? Error);

/// <summary>An unmatched file that cannot be identified from its path, shown for context only.</summary>
public sealed record UnmatchedSample(string Path, string Reason);

public sealed record UnmatchedPreview(
    IReadOnlyList<UnmatchedGroupPreview> Groups,
    int UnmatchedFileCount,
    int UnidentifiableCount,
    IReadOnlyList<UnmatchedSample> UnidentifiableSamples);

/// <summary>
/// One operator choice: create this TMDb entry under this library root. SamplePath is one of the
/// group's unmatched files; its title folder is stamped on the entry so the next scan links the
/// folder's files even when the folder spelling differs from the catalog title.
/// </summary>
public sealed record UnmatchedSelection(MediaType Type, string ProviderId, string RootFolder, string? SamplePath = null);

public sealed record UnmatchedFailure(MediaType MediaType, string ProviderId, string Reason);

public sealed record UnmatchedApplyResult(
    int Added,
    int Existing,
    int Failed,
    IReadOnlyList<string> AddedTitles,
    IReadOnlyList<string> ExistingTitles,
    IReadOnlyList<UnmatchedFailure> Failures);

/// <summary>
/// Bulk catalog creation from unmatched library files, for a fresh install whose catalog is empty:
/// the scan only links files to entries that already exist, so without this the operator would have
/// to add every title one file at a time. Preview groups ALL unmatched files (never the capped
/// review list) by parsed title and searches TMDb per group; it writes nothing. Preselection is
/// only a suggestion the operator reviews and confirms before anything is created (see
/// <see cref="Preselect"/>); it never applies on its own. Apply creates catalog entries and stamps
/// each entry with its group's title folder: no file is moved, renamed, copied or deleted, and
/// nothing links until a scan preview and apply afterwards.
/// </summary>
public sealed class UnmatchedCatalogService
{
    public const int MaxSelections = 2000;
    private const int MaxCandidates = 5;
    private const int MaxSamples = 5;
    private const int SearchConcurrency = 4;

    private readonly IDbContextFactory<OneArrDbContext> _db;
    private readonly LibraryReconciler _library;
    private readonly IMetadataProvider _metadata;
    private readonly MediaService _media;
    private readonly SettingsStore _settings;

    public UnmatchedCatalogService(IDbContextFactory<OneArrDbContext> db, LibraryReconciler library,
        IMetadataProvider metadata, MediaService media, SettingsStore settings)
    {
        _db = db;
        _library = library;
        _metadata = metadata;
        _media = media;
        _settings = settings;
    }

    /// <summary>Files sharing a parsed title, before any TMDb lookup.</summary>
    public sealed record UnmatchedGroup(MediaType MediaType, string? Title, int? Year, string RootFolder,
        int FileCount, string SamplePath, string? TmdbId);

    /// <summary>
    /// Groups unmatched files by (type, normalized parsed title, parsed year, containing root).
    /// Files whose path names a TMDb id group by that id instead, so one title in differently
    /// named folders stays one group. Files with no parsed title and no TMDb id cannot be
    /// identified safely and land in the unidentifiable bucket: counted, sampled, never imported.
    /// </summary>
    public static (IReadOnlyList<UnmatchedGroup> Groups, IReadOnlyList<UnmatchedFile> Unidentifiable) Group(
        IReadOnlyList<UnmatchedFile> files)
    {
        var groups = new Dictionary<string, (UnmatchedGroup Group, int Count)>();
        var unidentifiable = new List<UnmatchedFile>();
        foreach (var file in files)
        {
            var title = string.IsNullOrWhiteSpace(file.SuggestedTitle) ? null : file.SuggestedTitle.Trim();
            if (file.TmdbId is null && (title is null || LibraryMatcher.NormalizeTitle(title).Length == 0))
            {
                unidentifiable.Add(file);
                continue;
            }
            var key = file.TmdbId is not null
                ? $"{file.MediaType}|tmdb:{file.TmdbId}|{file.RootFolder}"
                : $"{file.MediaType}|{LibraryMatcher.NormalizeTitle(title!)}|{file.SuggestedYear}|{file.RootFolder}";
            if (groups.TryGetValue(key, out var existing))
                groups[key] = (existing.Group, existing.Count + 1);
            else
                groups[key] = (new UnmatchedGroup(file.MediaType, title, file.SuggestedYear, file.RootFolder, 1, file.Path, file.TmdbId), 1);
        }
        var ordered = groups.Values
            .Select(g => g.Group with { FileCount = g.Count })
            .OrderBy(g => g.MediaType)
            .ThenBy(g => g.Title ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Year ?? 0)
            .ThenBy(g => g.RootFolder, StringComparer.Ordinal)
            .ToList();
        return (ordered, unidentifiable);
    }

    /// <summary>
    /// The candidate to preselect, or null. Preselection is a suggestion in a list the operator
    /// reviews and confirms; nothing is created from it automatically. Rules, strongest first:
    /// a single exact normalized-title match whose year agrees; for a series with no parsed year,
    /// the first exact-title candidate in TMDb's (popularity) order, since show folders rarely
    /// carry a year and the popular show is almost always the one on disk; then a fuzzy match —
    /// a folder typo ("Skelton") or a short folder title against the catalog's full title — when
    /// one candidate is clearly closest and its year agrees. A movie with no parsed year is
    /// never preselected: same-title remakes are common and the path cannot tell them apart.
    /// </summary>
    public static string? Preselect(MediaType type, string? parsedTitle, int? parsedYear,
        IReadOnlyList<MetadataSearchResult> candidates)
    {
        if (string.IsNullOrWhiteSpace(parsedTitle)) return null;
        if (type == MediaType.Movie && parsedYear is null) return null;
        var wanted = LibraryMatcher.NormalizeTitle(parsedTitle);
        if (wanted.Length == 0) return null;
        var exact = candidates
            .Where(c => LibraryMatcher.NormalizeTitle(c.Title) == wanted)
            .Where(c => parsedYear is null || c.Year == parsedYear)
            .ToList();
        if (exact.Count == 1) return exact[0].ProviderId;
        if (exact.Count > 1)
            return type == MediaType.Series && parsedYear is null ? exact[0].ProviderId : null;

        var scored = candidates
            .Where(c => parsedYear is null || c.Year == parsedYear)
            .Select(c => (Candidate: c, Score: TitleSimilarity(wanted, LibraryMatcher.NormalizeTitle(c.Title))))
            .Where(s => s.Score >= FuzzyThreshold)
            .OrderByDescending(s => s.Score)
            .ToList();
        if (scored.Count == 0) return null;
        // Unique best by a clear margin; two close candidates stay on Skip for the operator.
        return scored.Count == 1 || scored[0].Score - scored[1].Score >= FuzzyMargin
            ? scored[0].Candidate.ProviderId
            : null;
    }

    private const double FuzzyThreshold = 0.85;
    private const double FuzzyMargin = 0.05;

    /// <summary>
    /// Similarity of two normalized titles, 0..1. Word-boundary prefix or token containment
    /// (short folder title vs full catalog title, or the reverse) scores high but below exact;
    /// otherwise the Levenshtein ratio, which absorbs folder typos.
    /// </summary>
    internal static double TitleSimilarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        var (shorter, longer) = a.Length < b.Length ? (a, b) : (b, a);
        var containment = 0.85 + 0.15 * shorter.Length / longer.Length;
        if (LibraryMatcher.IsWordPrefix(a, b)) return containment;
        var shorterTokens = shorter.Split(' ');
        var longerTokens = new HashSet<string>(longer.Split(' '), StringComparer.Ordinal);
        if (shorterTokens.Length >= 2 && shorterTokens.All(longerTokens.Contains)) return containment - 0.02;
        var distance = Levenshtein(a, b);
        return 1.0 - (double)distance / Math.Max(a.Length, b.Length);
    }

    private static int Levenshtein(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    public async Task<UnmatchedPreview> PreviewAsync(CancellationToken ct)
    {
        var files = await _library.UnmatchedFilesAsync(ct);
        var (groups, unidentifiable) = Group(files);

        // Bounded concurrency: a fresh library can mean hundreds of title searches, and TMDb
        // should not be hit with all of them at once. Order is preserved for the operator.
        var previews = new UnmatchedGroupPreview[groups.Count];
        using var gate = new SemaphoreSlim(SearchConcurrency);
        await Task.WhenAll(groups.Select(async (group, i) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                previews[i] = await PreviewGroupAsync(group, ct);
            }
            finally
            {
                gate.Release();
            }
        }));

        return new UnmatchedPreview(
            previews,
            files.Count,
            unidentifiable.Count,
            unidentifiable.Take(MaxSamples).Select(f => new UnmatchedSample(f.Path, f.Reason)).ToList());
    }

    private async Task<UnmatchedGroupPreview> PreviewGroupAsync(UnmatchedGroup group, CancellationToken ct)
    {
        // A TMDb id in the path is authoritative: look the entry up by id, never search by title
        // and risk preselecting a different title that happens to share the parsed name.
        if (group.TmdbId is not null)
        {
            try
            {
                var details = await _metadata.GetDetailsAsync(group.MediaType, group.TmdbId, ct);
                var candidate = new MetadataSearchResult(details.ProviderId, details.Title, details.Year, details.Overview, details.PosterPath);
                return new UnmatchedGroupPreview(group.MediaType, group.Title ?? details.Title, group.Year ?? details.Year,
                    group.RootFolder, group.FileCount, group.SamplePath, group.TmdbId, [candidate], group.TmdbId, null);
            }
            catch (Exception ex) when (IsLookupFailure(ex, ct))
            {
                // The id from the path is still the operator's best choice; surface the failure
                // alongside it instead of dropping the group or failing the whole preview.
                var candidate = new MetadataSearchResult(group.TmdbId, group.Title ?? $"TMDb {group.TmdbId}", group.Year, null, null);
                return new UnmatchedGroupPreview(group.MediaType, group.Title, group.Year,
                    group.RootFolder, group.FileCount, group.SamplePath, group.TmdbId, [candidate], group.TmdbId, ex.Message);
            }
        }

        try
        {
            var found = await _metadata.SearchAsync(group.MediaType, group.Title!, ct);
            var candidates = found.ToList();
            var preselected = Preselect(group.MediaType, group.Title, group.Year, candidates);
            if (preselected is null)
            {
                // The folder title can be wrong while the file name is right ("Star Wars
                // Skelton Crew" folder, "Star.Wars.Skeleton.Crew.S01E01" file): searching the
                // typo may return nothing useful in the top results. Search the sample file
                // name's title too and merge. A failed alternate search keeps the first
                // results — it never fails the group.
                var sampleName = group.SamplePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
                var alternate = LibraryMatcher.TitleFromFileName(group.MediaType, sampleName);
                if (!string.IsNullOrWhiteSpace(alternate.Title)
                    && LibraryMatcher.NormalizeTitle(alternate.Title) != LibraryMatcher.NormalizeTitle(group.Title!))
                {
                    try
                    {
                        var altFound = await _metadata.SearchAsync(group.MediaType, alternate.Title, ct);
                        candidates = candidates.Concat(altFound).DistinctBy(c => c.ProviderId).ToList();
                        preselected = Preselect(group.MediaType, group.Title, group.Year, candidates)
                            ?? Preselect(group.MediaType, alternate.Title, alternate.Year ?? group.Year, candidates);
                    }
                    catch (Exception ex) when (IsLookupFailure(ex, ct))
                    {
                        // Keep the first search's candidates and no preselection.
                    }
                }
            }
            var shown = candidates.Take(MaxCandidates).ToList();
            // The cap still applies to what is shown, but never hides the preselected pick.
            if (preselected is not null && shown.All(c => c.ProviderId != preselected))
            {
                var pick = candidates.First(c => c.ProviderId == preselected);
                if (shown.Count == MaxCandidates) shown[^1] = pick;
                else shown.Add(pick);
            }
            return new UnmatchedGroupPreview(group.MediaType, group.Title, group.Year,
                group.RootFolder, group.FileCount, group.SamplePath, null, shown, preselected, null);
        }
        catch (Exception ex) when (IsLookupFailure(ex, ct))
        {
            return new UnmatchedGroupPreview(group.MediaType, group.Title, group.Year,
                group.RootFolder, group.FileCount, group.SamplePath, null, [], null, ex.Message);
        }
    }

    private static bool IsLookupFailure(Exception ex, CancellationToken ct) =>
        ex is ExternalServiceException or ProviderNotConfiguredException or HttpRequestException
        || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    /// <summary>
    /// Creates the chosen catalog entries with the per-type default quality profile (the first
    /// profile when no default is set, matching the Add dialog's fallback). Each selection's root
    /// folder must be an enabled library root of the matching type, and the stored root path is
    /// what gets recorded. The group's title folder (from the sample path) is stamped as the
    /// entry's legacy path when it has none — for existing entries too, so re-applying repairs
    /// titles imported before stamping existed — and the next scan then links that folder's files
    /// regardless of title spelling. Failures are collected per item; titles already in the
    /// catalog count as existing, not errors. Files are never touched and nothing is linked here.
    /// </summary>
    public async Task<UnmatchedApplyResult> ApplyAsync(IReadOnlyList<UnmatchedSelection> selections, bool monitored, CancellationToken ct)
    {
        if (selections.Count is 0 or > MaxSelections)
            throw new ArgumentException($"Choose between 1 and {MaxSelections} titles to create");
        // The same title picked from two roots is one catalog entry; the first root wins and a
        // later scan links its files by title or TMDb id regardless of the recorded root folder.
        var chosen = selections.DistinctBy(s => (s.Type, s.ProviderId)).ToList();

        await using var db = await _db.CreateDbContextAsync(ct);
        var profiles = await db.QualityProfiles.AsNoTracking().OrderBy(p => p.Id).Select(p => p.Id).ToListAsync(ct);
        if (profiles.Count == 0)
            throw new ArgumentException("Create a quality profile in Settings first, then build the catalog again");
        var movieProfile = await DefaultProfileAsync(SettingKeys.DefaultMovieProfile, profiles, ct);
        var seriesProfile = await DefaultProfileAsync(SettingKeys.DefaultSeriesProfile, profiles, ct);
        var roots = await db.LibraryRoots.AsNoTracking().Where(r => r.Enabled).ToListAsync(ct);
        var windows = OperatingSystem.IsWindows();

        var added = new List<string>();
        var existing = new List<string>();
        var failures = new List<UnmatchedFailure>();
        foreach (var selection in chosen)
        {
            ct.ThrowIfCancellationRequested();
            var rootKey = LibraryPaths.Key(selection.RootFolder ?? "", windows);
            var root = roots.FirstOrDefault(r => r.MediaType == selection.Type && r.PathKey == rootKey);
            if (root is null)
            {
                failures.Add(new UnmatchedFailure(selection.Type, selection.ProviderId,
                    $"'{selection.RootFolder}' is not an enabled {(selection.Type == MediaType.Movie ? "movie" : "series")} library folder"));
                continue;
            }
            try
            {
                var profile = selection.Type == MediaType.Movie ? movieProfile : seriesProfile;
                var result = await _media.AddAsync(new AddMediaRequest(
                    selection.Type, selection.ProviderId, profile, root.Path, monitored,
                    MonitorSeasons: null, MonitorAllSeasons: true), ct);
                await StampTitleFolderAsync(db, result.Item.Id, selection, root.Path, windows, ct);
                if (result.Created) added.Add(result.Item.Title);
                else existing.Add(result.Item.Title);
            }
            catch (Exception ex) when (ex is ArgumentException or ExternalServiceException or ProviderNotConfiguredException
                                       or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                failures.Add(new UnmatchedFailure(selection.Type, selection.ProviderId, ex.Message));
            }
        }
        return new UnmatchedApplyResult(added.Count, existing.Count, failures.Count, added, existing, failures);
    }

    /// <summary>
    /// Records the group's title folder as the entry's legacy path when it has none, so the scan
    /// links by folder even when the folder name differs from the catalog title (typos, short
    /// titles, pack folders). An entry that already has a legacy path keeps it.
    /// </summary>
    private static async Task StampTitleFolderAsync(OneArrDbContext db, int itemId,
        UnmatchedSelection selection, string rootPath, bool windows, CancellationToken ct)
    {
        var folder = TitleFolder(selection.Type, selection.SamplePath, rootPath, windows);
        if (folder is null) return;
        var item = await db.MediaItems.FirstOrDefaultAsync(m => m.Id == itemId, ct);
        if (item is null || !string.IsNullOrEmpty(item.LegacyPath)) return;
        item.LegacyPath = folder;
        item.LegacySource = "bulk-import";
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The title folder for a sample file: for a series, the first folder below the root (season
    /// folders live under it); for a movie, the file's parent folder. Null when the sample is
    /// missing, outside the root, or sits directly in the root — stamping the root itself would
    /// claim every file under it for one title.
    /// </summary>
    internal static string? TitleFolder(MediaType type, string? samplePath, string rootPath, bool windows)
    {
        if (string.IsNullOrWhiteSpace(samplePath)) return null;
        var sample = samplePath.Trim();
        var root = rootPath.Trim().TrimEnd('\\', '/');
        if (root.Length == 0) return null;
        if (!LibraryPaths.IsWithin(LibraryPaths.Key(sample, windows), LibraryPaths.Key(root, windows), windows))
            return null;
        var sep = windows ? '\\' : '/';
        if (type == MediaType.Series)
        {
            var relative = sample[root.Length..].TrimStart('\\', '/');
            var cut = relative.IndexOfAny(['\\', '/']);
            if (cut <= 0) return null; // file directly in the root: no title folder
            return root + sep + relative[..cut];
        }
        var lastSep = windows ? sample.LastIndexOfAny(['\\', '/']) : sample.LastIndexOf('/');
        if (lastSep <= 0) return null;
        var parent = sample[..lastSep].TrimEnd('\\', '/');
        return LibraryPaths.Key(parent, windows) == LibraryPaths.Key(root, windows) ? null : parent;
    }

    /// <summary>The per-type default profile when it still exists, otherwise the first profile.</summary>
    private async Task<int> DefaultProfileAsync(string key, IReadOnlyList<int> profiles, CancellationToken ct)
    {
        var stored = await _settings.GetAsync(key, ct);
        return int.TryParse(stored, out var id) && profiles.Contains(id) ? id : profiles[0];
    }
}
