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

/// <summary>One operator choice: create this TMDb entry under this library root.</summary>
public sealed record UnmatchedSelection(MediaType Type, string ProviderId, string RootFolder);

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
/// review list) by parsed title and searches TMDb per group; it writes nothing. A candidate is
/// preselected only when it is the single exact title match whose year agrees — anything ambiguous
/// is left for the operator, never guessed. Apply creates catalog entries only: no file is moved,
/// renamed, copied or deleted, and nothing links until a scan preview and apply afterwards.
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
    /// The candidate to preselect, or null. Preselection requires exactly one candidate whose
    /// normalized title matches the parsed title exactly and whose year agrees with the parsed
    /// year. A movie with no parsed year is never preselected: same-title remakes are common and
    /// the path gives no way to tell them apart. A series with no parsed year preselects only
    /// when a single exact-title candidate exists at all.
    /// </summary>
    public static string? Preselect(MediaType type, string? parsedTitle, int? parsedYear,
        IReadOnlyList<MetadataSearchResult> candidates)
    {
        if (string.IsNullOrWhiteSpace(parsedTitle)) return null;
        if (type == MediaType.Movie && parsedYear is null) return null;
        var wanted = LibraryMatcher.NormalizeTitle(parsedTitle);
        var exact = candidates
            .Where(c => LibraryMatcher.NormalizeTitle(c.Title) == wanted)
            .Where(c => parsedYear is null || c.Year == parsedYear)
            .ToList();
        return exact.Count == 1 ? exact[0].ProviderId : null;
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
            var candidates = found.Take(MaxCandidates).ToList();
            return new UnmatchedGroupPreview(group.MediaType, group.Title, group.Year,
                group.RootFolder, group.FileCount, group.SamplePath, null, candidates,
                Preselect(group.MediaType, group.Title, group.Year, candidates), null);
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
    /// what gets recorded. Failures are collected per item; titles already in the catalog count
    /// as existing, not errors. Files are never touched and nothing is linked here.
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

    /// <summary>The per-type default profile when it still exists, otherwise the first profile.</summary>
    private async Task<int> DefaultProfileAsync(string key, IReadOnlyList<int> profiles, CancellationToken ct)
    {
        var stored = await _settings.GetAsync(key, ct);
        return int.TryParse(stored, out var id) && profiles.Contains(id) ? id : profiles[0];
    }
}
