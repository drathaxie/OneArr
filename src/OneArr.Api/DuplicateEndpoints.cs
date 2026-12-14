using OneArr.Infrastructure.Services;

namespace OneArr.Api;

/// <summary>
/// Duplicates page. GET is the preview (sets, keep-best recommendation, exact-duplicate flags,
/// reclaimable totals, per-file blocked reasons). Removal is POST apply with an explicit
/// confirmed flag and the preview's path+size per file; the service revalidates everything
/// (still present, still a duplicate, never the last copy, never seeding, unchanged since
/// preview) and moves files to quarantine — the recycle bin folder — never deleting them.
/// Quarantine entries can be undone; the retention purge is the only hard delete and only
/// touches quarantine contents past the retention window.
/// </summary>
public static class DuplicateEndpoints
{
    public sealed record ApplyBody(bool Confirmed, List<RemovalRequest>? Removals);
    public sealed record RetentionBody(int Days);
    public sealed record PurgeBody(bool Confirmed);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/duplicates", async (DuplicateService duplicates, CancellationToken ct) =>
            Results.Ok(await duplicates.GetPreviewAsync(ct)));

        api.MapPost("/duplicates/apply", async (ApplyBody body, DuplicateService duplicates, CancellationToken ct) =>
        {
            if (!body.Confirmed)
                throw new ArgumentException("Removal needs explicit confirmation after reviewing the preview");
            if (body.Removals is null || body.Removals.Count == 0)
                throw new ArgumentException("No files were selected for removal");
            return Results.Ok(await duplicates.ApplyAsync(body.Removals, ct));
        });

        api.MapGet("/duplicates/quarantine", async (DuplicateService duplicates, CancellationToken ct) =>
            Results.Ok(await duplicates.GetQuarantineAsync(ct)));

        api.MapPost("/duplicates/quarantine/{id:int}/undo", async (int id, DuplicateService duplicates, CancellationToken ct) =>
            Results.Ok(await duplicates.UndoAsync(id, ct)));

        api.MapPut("/duplicates/quarantine/retention", async (RetentionBody body, DuplicateService duplicates, CancellationToken ct) =>
        {
            var days = await duplicates.SetRetentionDaysAsync(body.Days, ct);
            return Results.Ok(new { retentionDays = days });
        });

        // Manual purge runs the same fenced retention purge as the hourly job: only quarantine
        // contents past the retention window, never a force-delete of everything held.
        api.MapPost("/duplicates/quarantine/purge", async (PurgeBody body, DuplicateService duplicates, CancellationToken ct) =>
        {
            if (!body.Confirmed)
                throw new ArgumentException("Purging needs explicit confirmation");
            return Results.Ok(await duplicates.PurgeExpiredAsync(ct));
        });
    }
}
