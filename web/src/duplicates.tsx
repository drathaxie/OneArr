import { useEffect, useMemo, useState } from "react";
import {
  api, formatBytes,
  type DuplicateApplyResult, type DuplicateFile, type DuplicateSet,
  type DuplicatesPreview, type QuarantineList,
} from "./api";
import { ConfirmDialog, ErrorLine, useLoad } from "./common";

// Duplicates page: preview -> flip keep choices / untick removals -> explicit confirm ->
// apply. Removal always means "move to quarantine" (the recycle bin folder from Settings),
// never delete. The server revalidates every file at apply time (still present, still a
// duplicate, never the last copy, never seeding, unchanged since preview) and reports
// per-file results, which are shown verbatim below. Quarantined files can be undone until
// the retention purge hard-deletes them past the retention window.

function fileName(path: string): string {
  const parts = path.split(/[\\/]/);
  return parts[parts.length - 1] || path;
}

function setTitle(set: DuplicateSet): string {
  if (set.kind === "movie") return set.year ? `${set.title} (${set.year})` : set.title;
  const s = String(set.seasonNumber ?? 0).padStart(2, "0");
  const e = String(set.episodeNumber ?? 0).padStart(2, "0");
  return `${set.title} S${s}E${e}${set.episodeTitle ? ` — ${set.episodeTitle}` : ""}`;
}

export function Duplicates() {
  const preview = useLoad<DuplicatesPreview>("/api/duplicates");
  const quarantine = useLoad<QuarantineList>("/api/duplicates/quarantine");
  const [keepChoice, setKeepChoice] = useState<Record<string, number>>({});
  const [removedIds, setRemovedIds] = useState<Set<number>>(new Set());
  const [confirmApply, setConfirmApply] = useState(false);
  const [confirmPurge, setConfirmPurge] = useState(false);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [applyResult, setApplyResult] = useState<DuplicateApplyResult | null>(null);
  const [retentionInput, setRetentionInput] = useState<string>("");

  const data = preview.data;

  // Seed keep/remove choices from the server recommendation whenever a fresh preview
  // arrives. Operator flips after that are local until the next reload.
  useEffect(() => {
    if (!data) return;
    const keeps: Record<string, number> = {};
    const removed = new Set<number>();
    for (const set of data.sets) {
      const keep = set.files.find((f) => f.recommendedKeep) ?? set.files[0];
      if (keep) keeps[set.key] = keep.mediaFileId;
      for (const f of set.files)
        if (!f.recommendedKeep && f.removable) removed.add(f.mediaFileId);
    }
    setKeepChoice(keeps);
    setRemovedIds(removed);
  }, [data]);

  useEffect(() => {
    if (quarantine.data) setRetentionInput(String(quarantine.data.retentionDays));
  }, [quarantine.data]);

  const filesById = useMemo(() => {
    const map = new Map<number, DuplicateFile>();
    for (const set of data?.sets ?? [])
      for (const f of set.files) map.set(f.mediaFileId, f);
    return map;
  }, [data]);

  const selected = [...removedIds]
    .map((id) => filesById.get(id))
    .filter((f): f is DuplicateFile => !!f && f.removable);
  const selectedBytes = selected.reduce((sum, f) => sum + f.sizeBytes, 0);

  function chooseKeep(set: DuplicateSet, fileId: number) {
    const previousKeep = keepChoice[set.key];
    setKeepChoice((prev) => ({ ...prev, [set.key]: fileId }));
    setRemovedIds((prev) => {
      const next = new Set(prev);
      next.delete(fileId);
      const old = previousKeep !== undefined ? filesById.get(previousKeep) : undefined;
      if (old && old.mediaFileId !== fileId && old.removable) next.add(old.mediaFileId);
      return next;
    });
  }

  function toggleRemoved(file: DuplicateFile, checked: boolean) {
    setRemovedIds((prev) => {
      const next = new Set(prev);
      if (checked) next.add(file.mediaFileId); else next.delete(file.mediaFileId);
      return next;
    });
  }

  async function run(action: () => Promise<string>) {
    setBusy(true); setMessage(null);
    try {
      setMessage(await action());
      preview.reload();
      quarantine.reload();
    } catch (e) {
      setMessage((e as Error).message);
    } finally {
      setBusy(false);
    }
  }

  async function apply() {
    setConfirmApply(false);
    await run(async () => {
      const result = await api<DuplicateApplyResult>("POST", "/api/duplicates/apply", {
        confirmed: true,
        removals: selected.map((f) => ({ mediaFileId: f.mediaFileId, path: f.path, sizeBytes: f.sizeBytes })),
      });
      setApplyResult(result);
      return `Moved ${result.movedCount} file(s) to quarantine (${formatBytes(result.reclaimedBytes)} reclaimed)` +
        (result.skippedCount > 0 ? `; ${result.skippedCount} skipped — see below.` : ".");
    });
  }

  return (
    <>
      <h1>Duplicates</h1>
      <p className="muted">
        Titles and episodes with more than one present file. The recommended keep is ranked by
        resolution, source, revision and codec efficiency; flip it per set if you disagree.
        Removing a file moves it to quarantine — the recycle bin folder from Settings — never
        deletes it. The last copy of a title or episode and files still seeding are never touched.
      </p>
      <ErrorLine message={preview.error ?? quarantine.error} />
      {data?.quarantine.problem && (
        <div className="card" role="alert"><p>{data.quarantine.problem}</p></div>
      )}
      {data && data.seeding.unreachableClients.length > 0 && (
        <div className="card" role="alert">
          <p>Seeding could not be checked for: {data.seeding.unreachableClients.join(", ")}.
            Files under a download path are treated as seeding and blocked until the client answers.</p>
        </div>
      )}
      {data?.seeding.warnings.map((w) => (
        <div className="card" role="alert" key={w}><p>{w}. Files under a download path are treated as seeding.</p></div>
      ))}

      {data && (
        <div className="card">
          <h2>{data.setCount} duplicate set(s) · {formatBytes(data.totalReclaimableBytes)} reclaimable</h2>
          {data.setCount === 0
            ? <p className="muted">No duplicates found. Every movie and episode has at most one present file.</p>
            : (
              <>
                <p className="muted">
                  Selected for quarantine: {selected.length} file(s), {formatBytes(selectedBytes)}.
                  {data.quarantine.folder && <> Destination: <span className="mono">{data.quarantine.folder}</span>.</>}
                </p>
                <div className="row">
                  <button className="primary" type="button" disabled={busy || selected.length === 0}
                    onClick={() => setConfirmApply(true)}>
                    Move selected to quarantine
                  </button>
                  <button type="button" disabled={busy} onClick={() => { preview.reload(); quarantine.reload(); }}>
                    Refresh preview
                  </button>
                </div>
              </>
            )}
        </div>
      )}

      {applyResult && (
        <div className="card">
          <h2>Last removal</h2>
          <ul className="results">
            {applyResult.results.map((r) => (
              <li key={r.mediaFileId}>
                <span className={r.moved ? "badge ok" : "badge warn"}>{r.moved ? "quarantined" : "skipped"}</span>{" "}
                <span className="mono">{fileName(r.path)}</span> — {r.message}
              </li>
            ))}
          </ul>
        </div>
      )}

      {data?.sets.map((set) => (
        <div className="card" key={set.key}>
          <h2>{setTitle(set)}</h2>
          <p className="muted">
            {set.files.length} files · {formatBytes(set.reclaimableBytes)} reclaimable with the recommended keep
            {set.hasExactDuplicates && <> · <span className="badge warn">exact duplicates</span></>}
          </p>
          <div className="table-wrap">
            <table>
              <thead>
                <tr><th>Keep</th><th>Remove</th><th>File</th><th>Quality</th><th>Size</th></tr>
              </thead>
              <tbody>
                {set.files.map((f) => (
                  <tr key={f.mediaFileId}>
                    <td>
                      <input type="radio" name={`keep-${set.key}`}
                        aria-label={`Keep ${fileName(f.path)}`}
                        checked={keepChoice[set.key] === f.mediaFileId}
                        onChange={() => chooseKeep(set, f.mediaFileId)} />
                      {f.recommendedKeep && <> <span className="badge ok">recommended</span></>}
                    </td>
                    <td>
                      <input type="checkbox"
                        aria-label={`Remove ${fileName(f.path)}`}
                        checked={removedIds.has(f.mediaFileId)}
                        disabled={!f.removable || keepChoice[set.key] === f.mediaFileId}
                        onChange={(e) => toggleRemoved(f, e.target.checked)} />
                    </td>
                    <td>
                      <span className="mono">{fileName(f.path)}</span>
                      <div className="muted mono">{f.path}</div>
                      {f.exactDuplicate && <span className="badge warn">exact duplicate</span>}{" "}
                      {f.coversMultipleEpisodes && <span className="badge">covers {f.episodeIds.length} episodes</span>}{" "}
                      {!f.probed && !f.probeFailed && <span className="badge">unprobed</span>}
                      {f.probeFailed && <span className="badge bad">probe failed</span>}
                      {f.blockedReason && <div className="muted">{f.blockedReason}</div>}
                    </td>
                    <td>{f.summary}</td>
                    <td>{formatBytes(f.sizeBytes)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      ))}

      <div className="card">
        <h2>Quarantine</h2>
        {quarantine.data && (
          <>
            <p className="muted">
              {quarantine.data.entries.length} file(s) held, {formatBytes(quarantine.data.totalBytes)}
              {quarantine.data.folder && <> in <span className="mono">{quarantine.data.folder}</span></>}.
              Undo moves a file back to its original path and refuses if something is already there.
              {quarantine.data.retentionDays > 0
                ? ` Files held longer than ${quarantine.data.retentionDays} day(s) are hard-deleted by the retention purge — the only delete in this feature.`
                : " Retention is set to never purge: held files stay until you undo them."}
            </p>
            {quarantine.data.entries.length > 0 && (
              <div className="table-wrap">
                <table>
                  <thead>
                    <tr><th>Original path</th><th>Quarantined</th><th>Size</th><th>Purge after</th><th></th></tr>
                  </thead>
                  <tbody>
                    {quarantine.data.entries.map((entry) => (
                      <tr key={entry.id}>
                        <td>
                          <span className="mono">{entry.originalPath}</span>
                          <div className="muted">{entry.reason}</div>
                          {!entry.filePresent && <span className="badge bad">missing from quarantine folder</span>}
                        </td>
                        <td>{new Date(entry.quarantinedAtUtc).toLocaleString()}</td>
                        <td>{formatBytes(entry.sizeBytes)}</td>
                        <td>{entry.purgeAfterUtc ? new Date(entry.purgeAfterUtc).toLocaleDateString() : "never"}</td>
                        <td>
                          <button type="button" disabled={busy || !entry.filePresent}
                            onClick={() => void run(async () => {
                              await api("POST", `/api/duplicates/quarantine/${entry.id}/undo`);
                              return `Moved back to ${entry.originalPath}.`;
                            })}>
                            Undo
                          </button>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
            <form onSubmit={(e) => {
              e.preventDefault();
              const days = Number(retentionInput);
              if (!Number.isInteger(days) || days < 0) { setMessage("Retention must be a whole number of days, 0 for never."); return; }
              void run(async () => {
                await api("PUT", "/api/duplicates/quarantine/retention", { days });
                return days === 0
                  ? "Retention set to never purge. Quarantined files are kept until undone."
                  : `Retention set to ${days} day(s).`;
              });
            }}>
              <label>Retention (days, 0 = never purge)
                <input aria-label="Retention days" inputMode="numeric" value={retentionInput}
                  onChange={(e) => setRetentionInput(e.target.value)} />
              </label>
              <div className="row">
                <button type="submit" disabled={busy}>Save retention</button>
                <button type="button" className="danger" disabled={busy || quarantine.data.retentionDays === 0}
                  onClick={() => setConfirmPurge(true)}>
                  Purge past retention now
                </button>
              </div>
            </form>
          </>
        )}
      </div>

      {message && <p aria-live="polite">{message}</p>}

      {confirmApply && (
        <ConfirmDialog
          title="Move duplicates to quarantine?"
          body={`${selected.length} file(s), ${formatBytes(selectedBytes)}, will be moved to quarantine` +
            `${data?.quarantine.folder ? ` (${data.quarantine.folder})` : ""}. Nothing is deleted: ` +
            `each file can be moved back from the quarantine list until the retention purge. ` +
            `Files that changed since this preview, are still seeding, or would leave a title ` +
            `or episode without a copy are skipped and reported.`}
          confirmLabel="Move to quarantine"
          onConfirm={() => void apply()}
          onCancel={() => setConfirmApply(false)}
        />
      )}
      {confirmPurge && quarantine.data && (
        <ConfirmDialog
          title="Purge quarantined files past retention?"
          body={`This hard-deletes quarantined files held longer than ${quarantine.data.retentionDays} day(s). ` +
            `Files inside the retention window are not touched. Deleted files cannot be undone.`}
          confirmLabel="Purge past retention"
          onConfirm={() => {
            setConfirmPurge(false);
            void run(async () => {
              const result = await api<{ message: string }>("POST", "/api/duplicates/quarantine/purge", { confirmed: true });
              return result.message;
            });
          }}
          onCancel={() => setConfirmPurge(false)}
        />
      )}
    </>
  );
}
