using OneArr.Infrastructure.Services;

namespace OneArr.Api;

/// <summary>
/// Re-encoder page. GET is status (rule, encoder capability with test verdicts, queue and
/// history). Preview is read-only and enqueues nothing; enqueue needs an explicit confirmed
/// flag plus the preview's path+size per file, and the service revalidates everything before
/// creating job rows. Queue operations are per job (pause/resume/cancel/retry) plus a
/// queue-wide pause. Originals are quarantined on a verified swap, never deleted.
/// </summary>
public static class ReencoderEndpoints
{
    public sealed record PreviewBody(ReencodeRuleDto? Rule);
    public sealed record EnqueueBody(bool Confirmed, ReencodeRuleDto Rule, List<ReencodeSelection>? Selections);
    public sealed record QueuePauseBody(bool Paused);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/reencoder", async (ReencoderService reencoder, CancellationToken ct) =>
            Results.Ok(await reencoder.GetStatusAsync(ct)));

        api.MapPut("/reencoder/rule", async (ReencodeRuleDto rule, ReencoderService reencoder, CancellationToken ct) =>
            Results.Ok(await reencoder.SaveRuleAsync(rule, ct)));

        api.MapPost("/reencoder/encoders/{name}/test", async (string name, ReencoderService reencoder, CancellationToken ct) =>
            Results.Ok(await reencoder.TestEncoderAsync(name, ct)));

        api.MapPost("/reencoder/preview", async (PreviewBody body, ReencoderService reencoder, CancellationToken ct) =>
            Results.Ok(await reencoder.PreviewAsync(body.Rule, ct)));

        api.MapPost("/reencoder/enqueue", async (EnqueueBody body, ReencoderService reencoder, CancellationToken ct) =>
        {
            if (!body.Confirmed)
                throw new ArgumentException("Queueing encodes needs explicit confirmation after reviewing the preview");
            if (body.Selections is null || body.Selections.Count == 0)
                throw new ArgumentException("No files were selected");
            return Results.Ok(await reencoder.EnqueueAsync(body.Rule, body.Selections, ct));
        });

        api.MapPost("/reencoder/jobs/{id:int}/pause", async (int id, ReencoderService reencoder, CancellationToken ct) =>
            Results.Ok(await reencoder.PauseJobAsync(id, ct)));

        api.MapPost("/reencoder/jobs/{id:int}/resume", async (int id, ReencoderService reencoder, CancellationToken ct) =>
            Results.Ok(await reencoder.ResumeJobAsync(id, ct)));

        api.MapPost("/reencoder/jobs/{id:int}/cancel", async (int id, ReencoderService reencoder, CancellationToken ct) =>
            Results.Ok(await reencoder.CancelJobAsync(id, ct)));

        api.MapPost("/reencoder/jobs/{id:int}/retry", async (int id, ReencoderService reencoder, CancellationToken ct) =>
            Results.Ok(await reencoder.RetryJobAsync(id, ct)));

        api.MapPost("/reencoder/queue/pause", async (QueuePauseBody body, ReencoderService reencoder, CancellationToken ct) =>
            Results.Ok(new { queuePaused = await reencoder.SetQueuePausedAsync(body.Paused, ct) }));
    }
}
