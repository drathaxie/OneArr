import { useEffect, useState } from "react";
import {
  api, formatBytes,
  type FfmpegStatusData, type ProbeFailure, type ToolStatus,
} from "./api";
import { ErrorLine, useLoad } from "./common";

// Settings > Media Probing. ffmpeg/ffprobe are detected from the configured path, then PATH,
// then the downloaded tools folder. When they are missing, the download button fetches the
// one hardcoded static build for this OS/arch (BtbN, SHA-256 verified) — there is no URL to
// type in. Probing reads library files with ffprobe and stores codec/duration/tracks;
// failures are listed as a library-health signal. Download and backfill run in the
// background on the server; this page polls while either is running.

const DOWNLOAD_ACTIVE = ["downloading", "verifying", "extracting"];

function sourceLabel(source: string | null): string {
  if (source === "settings") return "configured path";
  if (source === "PATH") return "found on PATH";
  if (source === "downloaded") return "downloaded by OneArr";
  return "";
}

function ToolLine({ name, tool }: { name: string; tool: ToolStatus }) {
  if (tool.found) {
    return (
      <p>
        <strong>{name}:</strong> {tool.version} <span className="muted">({sourceLabel(tool.source)})</span>
        <br /><span className="muted">{tool.path}</span>
      </p>
    );
  }
  return (
    <p>
      <strong>{name}:</strong> not found
      {tool.problem && <><br /><span className="muted">{tool.problem}</span></>}
    </p>
  );
}

export function ProbingSection() {
  const { data, error, reload } = useLoad<FfmpegStatusData>("/api/tools/ffmpeg");
  const failures = useLoad<{ count: number; failures: ProbeFailure[] }>("/api/tools/probe/failures");
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [pathInput, setPathInput] = useState("");
  const [pathTouched, setPathTouched] = useState(false);

  useEffect(() => {
    if (data && !pathTouched) setPathInput(data.tools.configuredPath ?? "");
  }, [data, pathTouched]);

  const downloadActive = data ? DOWNLOAD_ACTIVE.includes(data.tools.download.phase) : false;
  const backfillRunning = data?.backfill.running ?? false;
  useEffect(() => {
    if (!downloadActive && !backfillRunning) return;
    const timer = setInterval(() => { reload(); failures.reload(); }, 1000);
    return () => clearInterval(timer);
    // failures.reload is stable (useCallback in useLoad); reload likewise.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [downloadActive, backfillRunning, reload]);

  async function run(action: () => Promise<string>) {
    setBusy(true); setMessage(null);
    try {
      setMessage(await action());
      reload(); failures.reload();
    } catch (e) {
      setMessage((e as Error).message);
    } finally {
      setBusy(false);
    }
  }

  const tools = data?.tools;
  const missing = tools ? !tools.ffmpeg.found || !tools.ffprobe.found : false;
  const download = tools?.download;
  const counts = data?.counts;
  const backfill = data?.backfill;

  return (
    <>
      <h2>Media Probing</h2>
      <ErrorLine message={error} />
      <div className="card" id="probing-ffmpeg">
        <h2>ffmpeg &amp; ffprobe</h2>
        <p className="muted">OneArr reads each library file with ffprobe — video codec and size,
          bitrate, duration, container, audio and subtitle tracks — so quality decisions use
          what is actually in the file, not just its name. Probing only reads files; it never
          changes them.</p>
        {!data && <p className="muted">Loading…</p>}
        {tools && (
          <>
            <ToolLine name="ffmpeg" tool={tools.ffmpeg} />
            <ToolLine name="ffprobe" tool={tools.ffprobe} />
            <label>ffmpeg folder (optional override)
              <input aria-label="ffmpeg folder" value={pathInput}
                placeholder="Leave empty to use PATH or the downloaded copy"
                onChange={(e) => { setPathInput(e.target.value); setPathTouched(true); }} />
            </label>
            <div className="row">
              <button type="button" disabled={busy} onClick={() => void run(async () => {
                await api("PUT", "/api/tools/ffmpeg/path", { path: pathInput.trim() || null });
                setPathTouched(false);
                return pathInput.trim()
                  ? "ffmpeg folder saved. Detection above uses it first."
                  : "ffmpeg folder cleared. Detection falls back to PATH, then the downloaded copy.";
              })}>Save folder</button>
            </div>
            {missing && tools.downloadSupported && (
              <>
                <p className="muted">Download a static build from {tools.downloadSource}. It is
                  installed into {tools.toolsFolder} and verified before use; if anything fails,
                  nothing is installed and the previous state is kept. There is no download URL
                  to configure — the source is fixed.</p>
                <div className="row">
                  <button className="primary" type="button" disabled={busy || downloadActive}
                    onClick={() => void run(async () => {
                      await api("POST", "/api/tools/ffmpeg/download");
                      return "Downloading ffmpeg…";
                    })}>
                    Download ffmpeg
                  </button>
                </div>
              </>
            )}
            {missing && !tools.downloadSupported && (
              <p className="muted">{tools.downloadUnsupportedReason}</p>
            )}
            {download && download.phase !== "idle" && (
              <p aria-live="polite">
                {download.phase === "downloading" && (
                  <>Downloading ffmpeg… {formatBytes(download.bytesReceived)}
                    {download.totalBytes ? ` of ${formatBytes(download.totalBytes)}` : ""}</>
                )}
                {download.phase === "verifying" && "Verifying the download checksum…"}
                {download.phase === "extracting" && "Extracting ffmpeg and ffprobe…"}
                {download.phase === "done" && (download.message ?? "ffmpeg installed.")}
                {download.phase === "failed" && (download.message ?? "The ffmpeg download failed.")}
              </p>
            )}
          </>
        )}
      </div>

      <div className="card" id="probing-backfill">
        <h2>Probe library files</h2>
        <p className="muted">New files are probed automatically when a library scan links them or
          a download imports. The backfill covers files that were already in the library; it can
          be cancelled and run again later — it picks up whatever is still unprobed.</p>
        {counts && (
          <p>
            {counts.present} file(s) in the library: {counts.probed} probed,{" "}
            {counts.unprobed} unprobed
            {counts.failed > 0 && <>, <span className="badge bad">{counts.failed} failed</span></>}.
          </p>
        )}
        {backfill?.running ? (
          <>
            <p aria-live="polite">Probing… {backfill.done} of {backfill.total} file(s)
              {backfill.failed > 0 ? `, ${backfill.failed} failed` : ""}.</p>
            <div className="row">
              <button type="button" disabled={busy} onClick={() => void run(async () => {
                await api("POST", "/api/tools/probe/backfill/cancel");
                return "Cancelling the backfill…";
              })}>Cancel backfill</button>
            </div>
          </>
        ) : (
          <div className="row">
            <button className="primary" type="button"
              disabled={busy || !tools?.ffprobe.found || (counts?.unprobed ?? 0) === 0}
              onClick={() => void run(async () => {
                await api("POST", "/api/tools/probe/backfill", { retryFailed: false });
                return "Probing unprobed files…";
              })}>
              Probe unprobed files
            </button>
            {counts && counts.failed > 0 && (
              <button type="button" disabled={busy || !tools?.ffprobe.found}
                onClick={() => void run(async () => {
                  await api("POST", "/api/tools/probe/backfill", { retryFailed: true });
                  return "Retrying failed probes…";
                })}>
                Retry failed probes
              </button>
            )}
            {tools && !tools.ffprobe.found &&
              <span className="muted">ffprobe is needed first — download ffmpeg or set its folder above.</span>}
          </div>
        )}
        {backfill && !backfill.running && backfill.message &&
          <p aria-live="polite">{backfill.message}</p>}
      </div>

      <div className="card" id="probing-failures">
        <h2>Probe failures{failures.data && failures.data.count > 0 &&
          <> <span className="badge bad">{failures.data.count}</span></>}</h2>
        <p className="muted">Files ffprobe could not read — usually corrupt or incomplete.
          They stay in the library; this list is the health signal, nothing is removed.</p>
        <ErrorLine message={failures.error} />
        {failures.data && failures.data.count === 0 &&
          <p className="muted">No probe failures.</p>}
        {failures.data && failures.data.failures.length > 0 && (
          <table>
            <thead><tr><th>File</th><th>Problem</th></tr></thead>
            <tbody>
              {failures.data.failures.map((failure) => (
                <tr key={failure.mediaFileId}>
                  <td>{failure.path}</td>
                  <td>{failure.error}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
        {failures.data && failures.data.count > failures.data.failures.length &&
          <p className="muted">Showing the {failures.data.failures.length} most recent of {failures.data.count}.</p>}
      </div>
      {message && <p aria-live="polite">{message}</p>}
    </>
  );
}
