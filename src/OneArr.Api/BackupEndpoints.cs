using OneArr.Infrastructure.Services;

namespace OneArr.Api;

/// <summary>
/// Settings > Backup &amp; Restore. All routes sit behind the normal bearer-token middleware.
/// Creating a backup without a passphrase produces a secrets-excluded archive; with one, a
/// full passphrase-encrypted archive (see BackupService for the design). Restore is
/// preview -> explicit confirm -> staged apply, and takes effect on restart.
/// </summary>
public static class BackupEndpoints
{
    public sealed record CreateBackupBody(string? Passphrase);
    public sealed record ScheduleBody(bool Enabled, int IntervalHours, int Retention, string? Folder);
    public sealed record ApplyRestoreBody(string? StagingId, bool Confirmed);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/backups", async (BackupService backups, CancellationToken ct) =>
            Results.Ok(new
            {
                schedule = await backups.GetScheduleAsync(ct),
                backups = await backups.ListBackupsAsync(ct),
                pendingRestore = backups.HasPendingRestore,
            }));

        api.MapPost("/backups", async (CreateBackupBody body, BackupService backups, CancellationToken ct) =>
        {
            var info = await backups.CreateBackupAsync(
                string.IsNullOrEmpty(body.Passphrase) ? null : body.Passphrase, "manual", ct);
            return Results.Created($"/api/backups/{info.Name}/download", info);
        });

        api.MapPut("/backups/schedule", async (ScheduleBody body, BackupService backups, CancellationToken ct) =>
            Results.Ok(await backups.SetScheduleAsync(body.Enabled, body.IntervalHours, body.Retention, body.Folder, ct)));

        api.MapGet("/backups/{name}/download", async (string name, BackupService backups, CancellationToken ct) =>
        {
            var path = await backups.ResolveBackupPathAsync(name, ct);
            var contentType = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? "application/zip" : "application/octet-stream";
            return Results.File(File.OpenRead(path), contentType, name);
        });

        api.MapDelete("/backups/{name}", async (string name, BackupService backups, CancellationToken ct) =>
        {
            await backups.DeleteBackupAsync(name, ct);
            return Results.NoContent();
        });

        // Multipart: either an uploaded "file", or "name" for a backup already in the folder,
        // plus an optional "passphrase" for encrypted archives. Validation only; nothing is
        // replaced until the apply call below confirms the previewed staging id.
        api.MapPost("/backups/restore/preview", async (HttpRequest request, BackupService backups, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
                throw new ArgumentException("Choose a backup file to preview");
            var form = await request.ReadFormAsync(ct);
            var passphrase = form["passphrase"].ToString();
            var name = form["name"].ToString();
            var file = form.Files.GetFile("file");
            if (file is not null && file.Length > 0)
            {
                await using var stream = file.OpenReadStream();
                return Results.Ok(await backups.PreviewRestoreAsync(stream,
                    string.IsNullOrEmpty(passphrase) ? null : passphrase, ct));
            }
            if (!string.IsNullOrWhiteSpace(name))
                return Results.Ok(await backups.PreviewRestoreFromFolderAsync(name,
                    string.IsNullOrEmpty(passphrase) ? null : passphrase, ct));
            throw new ArgumentException("Choose a backup file to preview");
        });

        api.MapPost("/backups/restore/apply", async (ApplyRestoreBody body, BackupService backups, CancellationToken ct) =>
        {
            if (!body.Confirmed || string.IsNullOrWhiteSpace(body.StagingId))
                throw new ArgumentException("Preview the backup and confirm the restore before applying it");
            var message = await backups.ApplyRestoreAsync(body.StagingId, ct);
            return Results.Ok(new { message, restartRequired = true });
        });

        api.MapDelete("/backups/restore/pending", (BackupService backups) =>
        {
            backups.CancelPendingRestore();
            return Results.NoContent();
        });
    }
}
