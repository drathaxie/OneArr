using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using OneArr.Application;
using OneArr.Domain;
using OneArr.Infrastructure.Files;
using OneArr.Infrastructure.Http;
using OneArr.Infrastructure.Library;
using OneArr.Infrastructure.Legacy;
using OneArr.Infrastructure.Media;
using OneArr.Infrastructure.Persistence;
using OneArr.Infrastructure.Providers;
using OneArr.Infrastructure.Services;

namespace OneArr.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddOneArrInfrastructure(this IServiceCollection services, string databasePath, string? tmdbFallbackKey, Uri? tmdbBaseUri = null, string appVersion = "0.0.0")
    {
        services.AddDbContextFactory<OneArrDbContext>(o => o.UseSqlite($"Data Source={databasePath}"));

        // Every outbound client has a finite timeout; retries live in OutboundHttp.
        services.AddHttpClient(OutboundHttp.TmdbClient, c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient(OutboundHttp.TorznabClient, c => c.Timeout = TimeSpan.FromSeconds(30));
        // qBittorrent only: QBittorrentClient manages the SID cookie itself.
        // Automatic cookie handling must be off for this named client, or
        // the handler can consume Set-Cookie instead of exposing it to the
        // client (so a server-logged successful login looks like "no
        // session cookie") and a manually added Cookie header can be
        // suppressed. This is production-only: tests use a FakeFactory
        // handler, which is why the tests passed while the real Test
        // button failed. Other named clients are unchanged.
        services.AddHttpClient(OutboundHttp.QbittorrentClient, c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false });
        // Native tracker logins are never redirected automatically: credentials
        // and session cookies may only reach the configured trusted origin.
        services.AddHttpClient(NativeTrackerClient.ClientName, c => c.Timeout = TimeSpan.FromSeconds(25))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddHttpClient(OutboundHttp.LegacyClient, c => c.Timeout = TimeSpan.FromSeconds(20));
        // ffmpeg archive download (~100 MB): FfmpegToolsService bounds the whole attempt itself.
        services.AddHttpClient(FfmpegToolsService.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);
        // TVmaze's show lookup answers with a redirect whose Location holds the show id; it is read, not followed.
        services.AddHttpClient(NotificationService.ClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddHttpClient(TvmazeAirTimeProvider.ClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IAirTimeProvider, TvmazeAirTimeProvider>();

        services.AddSingleton<IReleaseParser, ReleaseParser>();
        services.AddSingleton<IReleaseRanker, ReleaseRanker>();
        services.AddSingleton<NativeTrackerClient>();
        services.AddSingleton<PublicRssClient>();
        services.AddSingleton<IIndexerClient, TorznabClient>();
        services.AddSingleton<IDownloadClient, QBittorrentClient>();
        services.AddSingleton<IImporter, SafeImporter>();
        services.AddSingleton<ILibraryFileSystem, LocalLibraryFileSystem>();
        services.AddSingleton<LibraryReconciler>();
        services.AddSingleton<ILegacyArrReader, LegacyArrReader>();
        services.AddSingleton<IClock, SystemClock>();

        services.AddSingleton<SettingsStore>();
        services.AddSingleton<IMetadataProvider>(sp =>
        {
            var settings = sp.GetRequiredService<SettingsStore>();
            return new TmdbMetadataProvider(
                sp.GetRequiredService<IHttpClientFactory>(),
                async () => await settings.GetAsync(SettingKeys.TmdbApiKey) is { Length: > 0 } stored ? stored : tmdbFallbackKey,
                tmdbBaseUri);
        });
        services.AddSingleton<MediaService>();
        services.AddSingleton<ReleaseService>();
        services.AddSingleton<DownloadService>();
        services.AddSingleton<JobRunner>();
        services.AddSingleton(new SearchPolicy());
        services.AddSingleton<WantedSearchService>();
        services.AddSingleton<RssSyncService>();
        services.AddSingleton<BlocklistService>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<ListImportService>();
        services.AddSingleton<UnmatchedCatalogService>();
        services.AddSingleton<DuplicateService>();
        services.AddSingleton<IProcessRunner, SystemProcessRunner>();
        // App-managed tools live beside the database, in the config folder.
        services.AddSingleton(sp => new FfmpegToolsService(
            sp.GetRequiredService<SettingsStore>(),
            sp.GetRequiredService<IProcessRunner>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<FfmpegToolsService>>(),
            Path.GetDirectoryName(Path.GetFullPath(databasePath))!));
        services.AddSingleton<MediaProbeService>();
        services.AddSingleton<ReencoderService>();
        // Own hosted loop, not a scheduler tick: encodes run for hours.
        services.AddHostedService<ReencoderWorker>();
        services.AddSingleton(sp => new BackupService(
            sp.GetRequiredService<IDbContextFactory<OneArrDbContext>>(),
            sp.GetRequiredService<SettingsStore>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<BackupService>>(),
            databasePath, appVersion));
        services.AddHostedService<BackgroundScheduler>();
        return services;
    }
}
