import { useEffect, useMemo, useState } from "react";
import {
  api, formatBytes,
  type EncoderStatus, type EncodersData, type ReencodeJob, type ReencodePreview,
  type ReencodeRule, type ReencoderStatus, type ReencodeEnqueueResult,
} from "./api";
import { ConfirmDialog, ErrorLine, useLoad } from "./common";

// Re-encoder page: encoder capability (listed is not usable — test encodes decide), one global
// rule, preview with labelled size estimates, explicit confirm, then a persistent queue.
// Originals move to quarantine on a verified swap and are never deleted by encoding; outputs
// that are not smaller by the rule's minimum are discarded with the original untouched.

function fileName(path: string): string {
  const parts = path.split(/[\\/]/);
  return parts[parts.length - 1] || path;
}

function encoderBadge(e: EncoderStatus): { text: string; cls: string } {
  if (!e.listed) return { text: "not in this ffmpeg", cls: "badge" };
  if (e.usable === true) return { text: e.testSpeed ? `usable · ${e.testSpeed}x test` : "usable", cls: "badge ok" };
  if (e.usable === false) return { text: "not usable here", cls: "badge bad" };
  return { text: e.hardware ? "untested hardware" : "listed, untested", cls: "badge warn" };
}

export function EncoderCard({ encoders, onTest, testing }: {
  encoders: EncodersData;
  onTest: (name: string) => void;
  testing: string | null;
}) {
  return (
    <div className="card" id="reencoder-encoders">
      <h2>Encoders</h2>
      {!encoders.ffmpegFound && <p role="alert">{encoders.problem}</p>}
      {encoders.ffmpegFound && (
        <>
          <p className="muted">
            Auto picks the first test-proven hardware encoder, else software
            (HEVC: <b>{encoders.autoHevcEncoder ?? "none usable"}</b>,
            AV1: <b>{encoders.autoAv1Encoder ?? "none usable"}</b>).
            An encoder ffmpeg lists is not assumed to work — NVENC without an NVIDIA GPU
            fails its test encode and is reported not usable.
            {encoders.hwaccels.length > 0 && <> Hardware acceleration methods: {encoders.hwaccels.join(", ")}.</>}
          </p>
          <div className="table-wrap">
            <table>
              <thead><tr><th>Encoder</th><th>Status</th><th>Test</th></tr></thead>
              <tbody>
                {encoders.encoders.map((e) => {
                  const badge = encoderBadge(e);
                  return (
                    <tr key={e.name}>
                      <td>
                        {e.label} <span className="mono muted">{e.name}</span>
                        {e.testMessage && <div className="muted">{e.testMessage}</div>}
                      </td>
                      <td><span className={badge.cls}>{badge.text}</span></td>
                      <td>
                        {e.name !== "copy" && (
                          <button type="button" disabled={!e.listed || testing !== null}
                            aria-label={`Test encode with ${e.name}`}
                            onClick={() => onTest(e.name)}>
                            {testing === e.name ? "Testing…" : "Test encode"}
                          </button>
                        )}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        </>
      )}
    </div>
  );
}

const ACTIVE = new Set(["Queued", "Running", "Paused"]);

export function Reencoder() {
  const status = useLoad<ReencoderStatus>("/api/reencoder");
  const [rule, setRule] = useState<ReencodeRule | null>(null);
  const [preview, setPreview] = useState<ReencodePreview | null>(null);
  const [selected, setSelected] = useState<Set<number>>(new Set());
  const [confirmEnqueue, setConfirmEnqueue] = useState(false);
  const [busy, setBusy] = useState(false);
  const [testing, setTesting] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);

  const data = status.data;
  useEffect(() => {
    if (data && rule === null) setRule(data.rule);
  }, [data, rule]);

  // Poll while the queue is active so progress/ETA and settled states stay current.
  const hasActive = (data?.jobs ?? []).some((j) => ACTIVE.has(j.status));
  useEffect(() => {
    if (!hasActive) return;
    const timer = setInterval(() => status.reload(), 4000);
    return () => clearInterval(timer);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [hasActive]);

  const selectedFiles = useMemo(
    () => (preview?.files ?? []).filter((f) => selected.has(f.mediaFileId) && !f.blockedReason),
    [preview, selected]);
  const selectedSavings = selectedFiles.reduce((sum, f) => sum + f.estimatedSavingsBytes, 0);

  async function run(action: () => Promise<string>) {
    setBusy(true); setMessage(null);
    try {
      setMessage(await action());
      status.reload();
    } catch (e) {
      setMessage((e as Error).message);
    } finally {
      setBusy(false);
    }
  }

  async function testEncoder(name: string) {
    setTesting(name); setMessage(null);
    try {
      const result = await api<EncoderStatus>("POST", `/api/reencoder/encoders/${name}/test`);
      setMessage(result.testMessage ?? `${name} test finished.`);
      status.reload();
    } catch (e) {
      setMessage((e as Error).message);
    } finally {
      setTesting(null);
    }
  }

  async function loadPreview() {
    if (!rule) return;
    await run(async () => {
      const result = await api<ReencodePreview>("POST", "/api/reencoder/preview", { rule });
      setPreview(result);
      setSelected(new Set(result.files.filter((f) => !f.blockedReason).map((f) => f.mediaFileId)));
      const selectable = result.files.filter((f) => !f.blockedReason).length;
      return `Preview: ${selectable} file(s) can be queued` +
        (result.resolvedEncoder ? ` with ${result.resolvedEncoder}` : "") +
        `. Nothing is queued until you confirm.`;
    });
  }

  async function enqueue() {
    if (!rule) return;
    setConfirmEnqueue(false);
    await run(async () => {
      const result = await api<ReencodeEnqueueResult>("POST", "/api/reencoder/enqueue", {
        confirmed: true,
        rule,
        selections: selectedFiles.map((f) => ({ mediaFileId: f.mediaFileId, path: f.path, sizeBytes: f.sizeBytes })),
      });
      setPreview(null);
      setSelected(new Set());
      return result.message +
        (result.skipped.length > 0 ? " " + result.skipped.map((s) => s.message).join(" ") : "");
    });
  }

  function patchRule(patch: Partial<ReencodeRule>) {
    setRule((prev) => (prev ? { ...prev, ...patch } : prev));
    setPreview(null);
  }

  const videoEncoders = (data?.encoders.encoders ?? []).filter(
    (e) => e.kind === "video" && rule && e.codec === rule.targetCodec);

  return (
    <>
      <h1>Re-encoder</h1>
      <p className="muted">
        Shrink oversized files (remuxes, old codecs) to HEVC or AV1 by rule. Preview first,
        confirm, then encodes run from a persistent queue. Every output is verified — duration,
        tracks, and at least the minimum savings — before anything moves; the original goes to
        quarantine (never deleted) and the replacement takes its place. Files still seeding are
        never touched, and HDR files are skipped unless you turn that off.
      </p>
      <ErrorLine message={status.error} />
      {data && <EncoderCard encoders={data.encoders} onTest={(n) => void testEncoder(n)} testing={testing} />}

      {rule && data && (
        <div className="card" id="reencoder-rule">
          <h2>Rule</h2>
          <div className="grid">
            <label>Media types
              <select aria-label="Media types" value={rule.mediaTypes}
                onChange={(e) => patchRule({ mediaTypes: e.target.value })}>
                <option value="all">Movies and series</option>
                <option value="movie">Movies only</option>
                <option value="series">Series only</option>
              </select>
            </label>
            <label>Minimum file size (GB)
              <input aria-label="Minimum file size GB" inputMode="decimal" value={rule.minSizeGb}
                onChange={(e) => patchRule({ minSizeGb: Number(e.target.value) })} />
            </label>
            <label>Source codecs (comma-separated)
              <input aria-label="Source codecs" value={rule.sourceCodecs}
                onChange={(e) => patchRule({ sourceCodecs: e.target.value })} />
            </label>
            <label>Target codec
              <select aria-label="Target codec" value={rule.targetCodec}
                onChange={(e) => patchRule({ targetCodec: e.target.value, encoderPreference: "auto" })}>
                <option value="hevc">HEVC (x265)</option>
                <option value="av1">AV1</option>
              </select>
            </label>
            <label>Quality (CRF/CQ, lower is better; 18–24 sane)
              <input aria-label="Quality" inputMode="numeric" value={rule.quality}
                onChange={(e) => patchRule({ quality: Number(e.target.value) })} />
            </label>
            <label>Encoder
              <select aria-label="Encoder preference" value={rule.encoderPreference}
                onChange={(e) => patchRule({ encoderPreference: e.target.value })}>
                <option value="auto">Auto (tested hardware, else software)</option>
                {videoEncoders.map((e) => (
                  <option key={e.name} value={e.name} disabled={!e.listed || e.usable === false}>
                    {e.label}{!e.listed ? " — not in this ffmpeg" : e.usable === false ? " — not usable here" : ""}
                  </option>
                ))}
              </select>
            </label>
            <label>Max height (downscale cap)
              <select aria-label="Max height" value={rule.maxHeight}
                onChange={(e) => patchRule({ maxHeight: Number(e.target.value) })}>
                <option value={0}>Keep resolution</option>
                <option value={2160}>2160p</option>
                <option value={1440}>1440p</option>
                <option value={1080}>1080p</option>
                <option value={720}>720p</option>
                <option value={480}>480p</option>
              </select>
            </label>
            <label>Minimum savings (% smaller or discard)
              <input aria-label="Minimum savings percent" inputMode="numeric" value={rule.minSavingsPercent}
                onChange={(e) => patchRule({ minSavingsPercent: Number(e.target.value) })} />
            </label>
            <label>Minimum bitrate floor (Mbps, 0 = off)
              <input aria-label="Minimum bitrate Mbps" inputMode="decimal" value={rule.minBitrateMbps}
                onChange={(e) => patchRule({ minBitrateMbps: Number(e.target.value) })} />
            </label>
            <label>Concurrent encodes
              <select aria-label="Concurrency" value={rule.concurrency}
                onChange={(e) => patchRule({ concurrency: Number(e.target.value) })}>
                <option value={1}>1</option>
                <option value={2}>2</option>
              </select>
            </label>
            <label>Schedule start hour (blank = no window)
              <input aria-label="Schedule start hour" inputMode="numeric"
                value={rule.scheduleStartHour ?? ""}
                onChange={(e) => patchRule({ scheduleStartHour: e.target.value === "" ? null : Number(e.target.value) })} />
            </label>
            <label>Schedule end hour
              <input aria-label="Schedule end hour" inputMode="numeric"
                value={rule.scheduleEndHour ?? ""}
                onChange={(e) => patchRule({ scheduleEndHour: e.target.value === "" ? null : Number(e.target.value) })} />
            </label>
          </div>
          <label className="row">
            <input type="checkbox" aria-label="Include remuxes" checked={rule.includeRemux}
              onChange={(e) => patchRule({ includeRemux: e.target.checked })} />
            Include remuxes whatever their codec
          </label>
          <label className="row">
            <input type="checkbox" aria-label="Skip HDR" checked={rule.skipHdr}
              onChange={(e) => patchRule({ skipHdr: e.target.checked })} />
            Skip HDR files (recommended: HDR metadata handling varies by encoder)
          </label>
          <p className="muted">
            Encodes only start inside the schedule window when one is set (local hours, may wrap
            past midnight); a running encode finishing outside it is fine.
            {!data.inScheduleWindow && " The queue is currently outside its window, so nothing new will start."}
          </p>
          <div className="row">
            <button type="button" disabled={busy}
              onClick={() => void run(async () => {
                const saved = await api<ReencodeRule>("PUT", "/api/reencoder/rule", rule);
                setRule(saved);
                return "Rule saved.";
              })}>
              Save rule
            </button>
            <button className="primary" type="button" disabled={busy} onClick={() => void loadPreview()}>
              Preview matches
            </button>
          </div>
        </div>
      )}

      {preview && (
        <div className="card">
          <h2>Preview — {preview.files.length} matching file(s)</h2>
          {preview.encoderProblem && <p role="alert">{preview.encoderProblem}</p>}
          {preview.seeding.unreachableClients.length > 0 && (
            <p role="alert">
              Seeding could not be checked for: {preview.seeding.unreachableClients.join(", ")}.
              Files under a download path are treated as seeding and blocked until the client answers.
            </p>
          )}
          <p className="muted">
            Estimated reclaimable for the selection: {formatBytes(Math.max(0, selectedSavings))} (estimate —
            real results vary with content; outputs that miss the minimum savings are discarded).
            {preview.unprobedCount > 0 && (
              <> {preview.unprobedCount} present file(s) are unprobed and excluded — run the probe
              backfill in Settings → Media Probing to include them.</>
            )}
            {preview.probeFailedCount > 0 && <> {preview.probeFailedCount} file(s) failed probing and are excluded.</>}
            {Object.entries(preview.excludedCounts).map(([reason, count]) => (
              <span key={reason}> {count} excluded: {reason}.</span>
            ))}
          </p>
          {preview.files.length > 0 && (
            <div className="table-wrap">
              <table>
                <thead>
                  <tr><th>Queue</th><th>File</th><th>Now</th><th>Size</th><th>Estimated</th></tr>
                </thead>
                <tbody>
                  {preview.files.map((f) => (
                    <tr key={f.mediaFileId}>
                      <td>
                        <input type="checkbox" aria-label={`Queue ${fileName(f.path)}`}
                          checked={selected.has(f.mediaFileId)}
                          disabled={!!f.blockedReason}
                          onChange={(e) => setSelected((prev) => {
                            const next = new Set(prev);
                            if (e.target.checked) next.add(f.mediaFileId); else next.delete(f.mediaFileId);
                            return next;
                          })} />
                      </td>
                      <td>
                        <span className="mono">{fileName(f.path)}</span>
                        <div className="muted">{f.title} · {f.mediaType}</div>
                        {f.blockedReason && <div className="muted">{f.blockedReason}</div>}
                      </td>
                      <td>
                        {f.videoCodec ?? "unknown"}
                        {f.videoHeight ? ` · ${f.videoHeight}p` : ""}
                        {f.source ? ` · ${f.source}` : ""}
                        {f.bitrateBps ? ` · ${(f.bitrateBps / 1_000_000).toFixed(1)} Mbps` : ""}
                      </td>
                      <td>{formatBytes(f.sizeBytes)}</td>
                      <td>
                        ~{formatBytes(f.estimatedOutputBytes)}
                        <div className="muted">saves ~{formatBytes(Math.max(0, f.estimatedSavingsBytes))} (estimate)</div>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
          <div className="row">
            <button className="primary" type="button"
              disabled={busy || selectedFiles.length === 0 || !preview.resolvedEncoder}
              onClick={() => setConfirmEnqueue(true)}>
              Queue {selectedFiles.length} encode(s)
            </button>
          </div>
        </div>
      )}

      {data && (
        <div className="card" id="reencoder-queue">
          <h2>Queue &amp; history</h2>
          <p className="muted">
            {data.runningCount} running. Pausing a running encode stops it and discards the temp
            output; resuming re-encodes from the start. The queue survives restarts — a job
            interrupted by shutdown is queued again.
          </p>
          <div className="row">
            <button type="button" disabled={busy}
              onClick={() => void run(async () => {
                const result = await api<{ queuePaused: boolean }>("POST", "/api/reencoder/queue/pause",
                  { paused: !data.queuePaused });
                return result.queuePaused
                  ? "Queue paused: no new encodes will start (running ones finish)."
                  : "Queue resumed.";
              })}>
              {data.queuePaused ? "Resume queue" : "Pause queue"}
            </button>
            <button type="button" disabled={busy} onClick={() => status.reload()}>Refresh</button>
          </div>
          {data.jobs.length === 0
            ? <p className="muted">No encodes queued or run yet.</p>
            : (
              <div className="table-wrap">
                <table>
                  <thead><tr><th>File</th><th>Status</th><th>Progress</th><th></th></tr></thead>
                  <tbody>
                    {data.jobs.map((job) => (
                      <JobRow key={job.id} job={job} busy={busy}
                        onAction={(action) => void run(async () => {
                          await api("POST", `/api/reencoder/jobs/${job.id}/${action}`);
                          return `${action} requested for ${fileName(job.sourcePath)}.`;
                        })} />
                    ))}
                  </tbody>
                </table>
              </div>
            )}
        </div>
      )}

      {message && <p aria-live="polite">{message}</p>}

      {confirmEnqueue && rule && preview && (
        <ConfirmDialog
          title="Queue these encodes?"
          body={`${selectedFiles.length} file(s) will be encoded to ${rule.targetCodec} at quality ${rule.quality} ` +
            `with ${preview.resolvedEncoder}, estimated to reclaim ~${formatBytes(Math.max(0, selectedSavings))} (estimate). ` +
            `Each output is verified before anything moves; originals go to quarantine, never deleted, ` +
            `and outputs that are not at least ${rule.minSavingsPercent}% smaller are discarded with the original kept. ` +
            `Files that changed since this preview or are still seeding are skipped and reported.`}
          confirmLabel="Queue encodes"
          onConfirm={() => void enqueue()}
          onCancel={() => setConfirmEnqueue(false)}
        />
      )}
    </>
  );
}

function JobRow({ job, busy, onAction }: {
  job: ReencodeJob;
  busy: boolean;
  onAction: (action: "pause" | "resume" | "cancel" | "retry") => void;
}) {
  const badgeCls = job.status === "Done" ? "badge ok"
    : job.status === "Failed" ? "badge bad"
    : job.status === "Running" ? "badge warn" : "badge";
  return (
    <tr>
      <td>
        <span className="mono">{fileName(job.sourcePath)}</span>
        <div className="muted">
          {formatBytes(job.sourceSizeBytes)}
          {job.outputSizeBytes !== null && <> → {formatBytes(job.outputSizeBytes)}</>}
          {" · "}{job.targetCodec} q{job.quality} · {job.encoder}
          {job.attempts > 1 && <> · attempt {job.attempts}</>}
        </div>
        {job.message && <div className="muted">{job.message}</div>}
        {job.logTail && (
          <details>
            <summary>ffmpeg log</summary>
            <pre className="mono">{job.logTail}</pre>
          </details>
        )}
      </td>
      <td><span className={badgeCls}>{job.status}</span></td>
      <td>
        {job.status === "Running" && (
          <>
            <progress value={job.progressPercent} max={100} aria-label={`Encode progress ${job.progressPercent}%`} />
            <div className="muted">
              {job.progressPercent.toFixed(0)}%
              {job.etaSeconds !== null && <> · ~{Math.ceil(job.etaSeconds / 60)} min left</>}
            </div>
          </>
        )}
      </td>
      <td>
        <div className="row">
          {(job.status === "Queued" || job.status === "Running") && (
            <button type="button" disabled={busy} onClick={() => onAction("pause")}>Pause</button>
          )}
          {job.status === "Paused" && (
            <button type="button" disabled={busy} onClick={() => onAction("resume")}>Resume</button>
          )}
          {(job.status === "Queued" || job.status === "Paused" || job.status === "Running") && (
            <button type="button" disabled={busy} onClick={() => onAction("cancel")}>Cancel</button>
          )}
          {(job.status === "Failed" || job.status === "DiscardedNotSmaller"
            || job.status === "Skipped" || job.status === "Cancelled") && (
            <button type="button" disabled={busy} onClick={() => onAction("retry")}>Retry</button>
          )}
        </div>
      </td>
    </tr>
  );
}

/** Settings → Re-encoder: encoder capability and test encodes; the rule, preview and queue
 * live on the Re-encoder page. */
export function ReencoderSettingsSection() {
  const status = useLoad<ReencoderStatus>("/api/reencoder");
  const [testing, setTesting] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  return (
    <>
      <p className="muted">
        Encoder detection and test encodes for the re-encoder. The rule, preview and queue are
        on the Re-encoder page in Operations. A listed encoder is not assumed usable: run a test
        encode and hardware that cannot actually encode is reported not usable.
      </p>
      <ErrorLine message={status.error} />
      {status.data && (
        <EncoderCard encoders={status.data.encoders} testing={testing}
          onTest={(name) => {
            setTesting(name); setMessage(null);
            api<EncoderStatus>("POST", `/api/reencoder/encoders/${name}/test`)
              .then((result) => { setMessage(result.testMessage); status.reload(); })
              .catch((e: Error) => setMessage(e.message))
              .finally(() => setTesting(null));
          }} />
      )}
      {message && <p aria-live="polite">{message}</p>}
    </>
  );
}
