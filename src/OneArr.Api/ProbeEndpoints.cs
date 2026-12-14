using OneArr.Domain;
using OneArr.Infrastructure.Media;
using OneArr.Infrastructure.Services;

namespace OneArr.Api;

/// <summary>
/// Settings &gt; Media Probing. All routes sit behind the normal bearer-token middleware.
/// Detection reports where ffmpeg/ffprobe were found (settings path, PATH, or the downloaded
/// tools folder) and their versions. The download button fetches the one hardcoded BtbN
/// static build for this OS/arch (see FfmpegToolsService) — there is deliberately no way to
/// supply a download URL. Download and backfill run in the background; the status route is
/// polled for progress. Probe failures are the library-health list.
/// </summary>
public static class ProbeEndpoints
{
    public sealed record FfmpegPathBody(string? Path);
    public sealed record BackfillBody(bool RetryFailed);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/tools/ffmpeg", async (FfmpegToolsService tools, MediaProbeService probe, CancellationToken ct) =>
            Results.Ok(new
            {
                tools = await tools.GetStatusAsync(ct),
                counts = await probe.GetCountsAsync(ct),
                backfill = probe.BackfillState,
            }));

        // Path override: a folder containing ffmpeg/ffprobe, or the ffmpeg binary itself.
        // Empty clears it, falling back to PATH and the downloaded tools folder.
        api.MapPut("/tools/ffmpeg/path", async (FfmpegPathBody body, SettingsStore settings,
            FfmpegToolsService tools, MediaProbeService probe, CancellationToken ct) =>
        {
            var path = body.Path?.Trim();
            if (!string.IsNullOrEmpty(path) && !Directory.Exists(path) && !File.Exists(path))
                throw new ArgumentException($"That path does not exist: {path}");
            await settings.SetAsync(SettingKeys.FfmpegPath, string.IsNullOrEmpty(path) ? null : path, ct);
            tools.InvalidateStatus();
            return Results.Ok(new
            {
                tools = await tools.GetStatusAsync(ct),
                counts = await probe.GetCountsAsync(ct),
                backfill = probe.BackfillState,
            });
        });

        api.MapPost("/tools/ffmpeg/download", (FfmpegToolsService tools) =>
        {
            if (!tools.TryStartDownload(out var error)) throw new ArgumentException(error);
            return Results.Accepted("/api/tools/ffmpeg", tools.DownloadState);
        });

        api.MapPost("/tools/probe/backfill", async (BackfillBody body, MediaProbeService probe, CancellationToken ct) =>
        {
            var (started, refusal) = await probe.TryStartBackfillAsync(body.RetryFailed, ct);
            if (!started) throw new ArgumentException(refusal);
            return Results.Accepted("/api/tools/ffmpeg", probe.BackfillState);
        });

        api.MapPost("/tools/probe/backfill/cancel", (MediaProbeService probe) =>
        {
            probe.CancelBackfill();
            return Results.Ok(probe.BackfillState);
        });

        api.MapGet("/tools/probe/failures", async (MediaProbeService probe, CancellationToken ct) =>
        {
            var (count, failures) = await probe.GetFailuresAsync(100, ct);
            return Results.Ok(new { count, failures });
        });
    }
}
