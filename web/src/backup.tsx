import { useEffect, useState } from "react";
import {
  api, apiDownload, apiUpload, formatBytes,
  type BackupInfo, type BackupsData, type RestorePreview,
} from "./api";
import { ErrorLine, useLoad } from "./common";

// Settings > Backup & Restore. Two archive modes, stated plainly in the copy below:
// default backups have every secret scrubbed out of the database copy; a passphrase
// backup is a full archive (secrets included) encrypted with that passphrase, which
// is never stored. Restore is preview -> explicit confirm -> staged apply on restart.

function modeLabel(backup: BackupInfo): string {
  return backup.secretsMode === "encrypted" ? "Encrypted (includes secrets)" : "Secrets excluded";
}

function when(iso: string | null): string {
  return iso ? new Date(iso).toLocaleString() : "never";
}

export function BackupSection() {
  const { data, error, reload } = useLoad<BackupsData>("/api/backups");
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function run(action: () => Promise<string>) {
    setBusy(true); setMessage(null);
    try {
      setMessage(await action());
      reload();
    } catch (e) {
      setMessage((e as Error).message);
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <h2>Backup &amp; Restore</h2>
      <ErrorLine message={error} />
      {data?.pendingRestore && (
        <div className="card" role="alert">
          <h2>Restore staged — restart required</h2>
          <p>A confirmed restore is staged and will replace the current database when OneArr next
            restarts. The current database file is kept beside the restored one, never deleted.
            Until then nothing has changed, and you can still cancel.</p>
          <button type="button" disabled={busy} onClick={() => void run(async () => {
            await api("DELETE", "/api/backups/restore/pending");
            return "Staged restore cancelled. The current database stays as it is.";
          })}>Cancel staged restore</button>
        </div>
      )}
      <CreateBackup busy={busy} run={run} />
      <BackupList data={data} busy={busy} run={run} />
      <ScheduleForm data={data} busy={busy} run={run} />
      <RestoreFlow data={data} busy={busy} run={run} />
      {message && <p aria-live="polite">{message}</p>}
    </>
  );
}

type Run = (action: () => Promise<string>) => Promise<void>;

function CreateBackup({ busy, run }: { busy: boolean; run: Run }) {
  const [encrypt, setEncrypt] = useState(false);
  const [passphrase, setPassphrase] = useState("");
  const [confirm, setConfirm] = useState("");

  return (
    <div className="card" id="backup-create">
      <h2>Create backup</h2>
      <p className="muted">A backup holds OneArr&apos;s database and settings — catalog, profiles, roots,
        indexers, clients and options. Media files themselves are never copied or touched.</p>
      <p className="muted"><strong>By default, secrets are excluded:</strong> the administrator password,
        TMDb key, indexer API keys, download-client passwords, notification webhook and tracker
        credentials are scrubbed out of the copy, so the zip is safe to store anywhere. After restoring
        one, secrets already on this install are kept where they still match; the rest are re-entered.</p>
      <label className="inline">
        <input type="checkbox" checked={encrypt} onChange={(e) => setEncrypt(e.target.checked)} />
        {" "}Include secrets, encrypted with a passphrase
      </label>
      {encrypt && (
        <>
          <p className="muted">The whole archive is encrypted with this passphrase (at least 12 characters).
            It is never stored: lose the passphrase and the backup cannot be restored. This is the only
            mode that carries tracker credentials and the administrator password to a new machine.</p>
          <label>Backup passphrase
            <input type="password" aria-label="Backup passphrase" value={passphrase}
              onChange={(e) => setPassphrase(e.target.value)} autoComplete="new-password" />
          </label>
          <label>Repeat passphrase
            <input type="password" aria-label="Repeat passphrase" value={confirm}
              onChange={(e) => setConfirm(e.target.value)} autoComplete="new-password" />
          </label>
        </>
      )}
      <div className="row">
        <button className="primary" type="button"
          disabled={busy || (encrypt && (passphrase.length < 12 || passphrase !== confirm))}
          onClick={() => void run(async () => {
            const info = await api<BackupInfo>("POST", "/api/backups",
              { passphrase: encrypt ? passphrase : null });
            setPassphrase(""); setConfirm("");
            return `Backup ${info.name} created (${formatBytes(info.sizeBytes)}, ${modeLabel(info).toLowerCase()}).`;
          })}>
          Back up now
        </button>
        {encrypt && passphrase.length > 0 && passphrase !== confirm &&
          <span className="muted">Passphrases do not match yet.</span>}
      </div>
    </div>
  );
}

function BackupList({ data, busy, run }: { data: BackupsData | null; busy: boolean; run: Run }) {
  const [confirmDelete, setConfirmDelete] = useState<string | null>(null);
  return (
    <div className="card" id="backup-list">
      <h2>Backups</h2>
      {!data && <p className="muted">Loading…</p>}
      {data && data.backups.length === 0 &&
        <p className="muted">No backups yet in {data.schedule.folder}.</p>}
      {data && data.backups.length > 0 && (
        <table>
          <thead>
            <tr><th>File</th><th>Created</th><th>Size</th><th>Secrets</th><th /></tr>
          </thead>
          <tbody>
            {data.backups.map((backup) => (
              <tr key={backup.name}>
                <td>{backup.name}</td>
                <td>{when(backup.createdUtc)}</td>
                <td>{formatBytes(backup.sizeBytes)}</td>
                <td>{modeLabel(backup)}</td>
                <td>
                  <div className="row">
                    <button type="button" disabled={busy} onClick={() => void run(async () => {
                      await apiDownload(`/api/backups/${encodeURIComponent(backup.name)}/download`, backup.name);
                      return `Downloading ${backup.name}.`;
                    })}>Download</button>
                    {confirmDelete === backup.name ? (
                      <button type="button" disabled={busy} onClick={() => void run(async () => {
                        await api("DELETE", `/api/backups/${encodeURIComponent(backup.name)}`);
                        setConfirmDelete(null);
                        return `Deleted ${backup.name}.`;
                      })}>Confirm delete</button>
                    ) : (
                      <button type="button" disabled={busy}
                        onClick={() => setConfirmDelete(backup.name)}>Delete</button>
                    )}
                  </div>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {data && <p className="muted">Stored in {data.schedule.folder}. Copy backups somewhere off this
        machine — a backup on the same disk does not survive losing the disk.</p>}
    </div>
  );
}

function ScheduleForm({ data, busy, run }: { data: BackupsData | null; busy: boolean; run: Run }) {
  const [enabled, setEnabled] = useState(true);
  const [intervalHours, setIntervalHours] = useState(24);
  const [retention, setRetention] = useState(7);
  const [folder, setFolder] = useState("");

  useEffect(() => {
    if (!data) return;
    setEnabled(data.schedule.enabled);
    setIntervalHours(data.schedule.intervalHours);
    setRetention(data.schedule.retention);
    setFolder(data.schedule.folder);
  }, [data]);

  return (
    <div className="card" id="backup-schedule">
      <h2>Scheduled backups</h2>
      <p className="muted">Scheduled backups always exclude secrets — a passphrase would have to be
        stored to encrypt them, which would defeat the encryption. Only the newest backups are kept;
        pre-restore safety backups and other files in the folder are never pruned.</p>
      <label className="inline">
        <input type="checkbox" checked={enabled} onChange={(e) => setEnabled(e.target.checked)} />
        {" "}Back up automatically
      </label>
      <label>Every (hours)
        <input type="number" aria-label="Backup interval hours" min={1} max={720} value={intervalHours}
          onChange={(e) => setIntervalHours(Number(e.target.value))} />
      </label>
      <label>Keep newest
        <input type="number" aria-label="Backups to keep" min={1} max={100} value={retention}
          onChange={(e) => setRetention(Number(e.target.value))} />
      </label>
      <label>Backup folder
        <input aria-label="Backup folder" value={folder} onChange={(e) => setFolder(e.target.value)} />
      </label>
      {data && (
        <p className="muted">
          Last successful backup: {when(data.schedule.lastSuccessUtc)}.
          {data.schedule.enabled && <> Next due: {when(data.schedule.nextDueUtc)}.</>}
          {data.schedule.lastError && <> Last failure: {data.schedule.lastError}</>}
        </p>
      )}
      <button className="primary" type="button" disabled={busy} onClick={() => void run(async () => {
        await api("PUT", "/api/backups/schedule", { enabled, intervalHours, retention, folder });
        return "Backup schedule saved.";
      })}>Save schedule</button>
    </div>
  );
}

function RestoreFlow({ data, busy, run }: { data: BackupsData | null; busy: boolean; run: Run }) {
  const [file, setFile] = useState<File | null>(null);
  const [selected, setSelected] = useState("");
  const [passphrase, setPassphrase] = useState("");
  const [preview, setPreview] = useState<RestorePreview | null>(null);
  const [previewError, setPreviewError] = useState<string | null>(null);
  const [previewing, setPreviewing] = useState(false);

  async function doPreview() {
    setPreviewing(true); setPreviewError(null); setPreview(null);
    try {
      const form = new FormData();
      if (file) form.append("file", file);
      else if (selected) form.append("name", selected);
      if (passphrase) form.append("passphrase", passphrase);
      setPreview(await apiUpload<RestorePreview>("/api/backups/restore/preview", form));
    } catch (e) {
      setPreviewError((e as Error).message);
    } finally {
      setPreviewing(false);
    }
  }

  const rows: [string, number, number][] = preview ? [
    ["Media items", preview.current.mediaItems, preview.archive.mediaItems],
    ["Quality profiles", preview.current.qualityProfiles, preview.archive.qualityProfiles],
    ["Library roots", preview.current.libraryRoots, preview.archive.libraryRoots],
    ["Settings", preview.current.settingsKeys, preview.archive.settingsKeys],
    ["Indexers", preview.current.indexers, preview.archive.indexers],
    ["Download clients", preview.current.downloadClients, preview.archive.downloadClients],
  ] : [];

  return (
    <div className="card" id="backup-restore">
      <h2>Restore</h2>
      <p className="muted">Preview first: the archive is validated and compared with the current
        database, and nothing changes until you confirm. Confirming takes a safety backup of the
        current state and stages the restore; it takes effect when OneArr restarts, and the replaced
        database file is kept, never deleted. A damaged or incompatible archive changes nothing.</p>
      <label>Backup file to upload
        <input type="file" aria-label="Backup file to upload" accept=".zip,.onearrbackup"
          onChange={(e) => { setFile(e.target.files?.[0] ?? null); setPreview(null); }} />
      </label>
      <label>Or a backup already on this machine
        <select aria-label="Existing backup" value={selected}
          onChange={(e) => { setSelected(e.target.value); setPreview(null); }}>
          <option value="">Choose…</option>
          {(data?.backups ?? []).map((b) => (
            <option key={b.name} value={b.name}>{b.name} ({modeLabel(b)})</option>
          ))}
        </select>
      </label>
      <label>Passphrase (encrypted backups only)
        <input type="password" aria-label="Restore passphrase" value={passphrase}
          onChange={(e) => setPassphrase(e.target.value)} autoComplete="off" />
      </label>
      <div className="row">
        <button type="button" disabled={previewing || busy || (!file && !selected)}
          onClick={() => void doPreview()}>
          Preview restore
        </button>
      </div>
      <ErrorLine message={previewError} />
      {preview && (
        <div aria-live="polite">
          <h3>Restore preview</h3>
          <p className="muted">Backup from {when(preview.createdUtc)} (OneArr {preview.appVersion},
            {" "}{preview.secretsMode === "encrypted" ? "encrypted, includes secrets" : "secrets excluded"}).
            Current counts are replaced by the backup counts:</p>
          <table>
            <thead><tr><th /><th>Current</th><th>After restore</th></tr></thead>
            <tbody>
              {rows.map(([label, current, archive]) => (
                <tr key={label}><td>{label}</td><td>{current}</td><td>{archive}</td></tr>
              ))}
            </tbody>
          </table>
          <ul>
            {preview.warnings.map((warning) => <li key={warning}>{warning}</li>)}
          </ul>
          <div className="row">
            <button className="primary" type="button" disabled={busy} onClick={() => void run(async () => {
              const result = await api<{ message: string; restartRequired: boolean }>(
                "POST", "/api/backups/restore/apply",
                { stagingId: preview.stagingId, confirmed: true });
              setPreview(null); setPassphrase("");
              return result.message;
            })}>Confirm restore</button>
            <button type="button" disabled={busy} onClick={() => setPreview(null)}>Cancel</button>
          </div>
        </div>
      )}
    </div>
  );
}
