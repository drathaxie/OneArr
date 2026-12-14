import { useEffect, useState, type FormEvent } from "react";
import { api, formatBytes, type MetadataResult, type QualityProfile } from "./api";

type Root = { id: number; mediaType: string; path: string; label: string | null; lastState: string; lastMessage: string | null; lastSuccessfulScanUtc: string | null };
type Mapping = { id?: number; mediaType: string; sourcePrefix: string; targetPrefix: string };
type Status = { windows: boolean; automation: { allowed: boolean; reason: string }; roots: Root[]; mappings: Mapping[] };
type Entry = { path: string; key?: string; method?: string; reason?: string; mediaType?: string; candidateIds?: number[]; suggestedTitle?: string | null; suggestedYear?: number | null; tmdbId?: string | null };
type RootReport = { id: number; path: string; state: string; message: string | null; filesFound: number; skippedReparsePoints: number; unreadableFolders: number; complete: boolean; incompleteReason: string | null };
type Plan = {
  planId: number;
  plan: {
    roots: RootReport[]; links: (Entry & { sizeBytes: number; resolution?: number | null; mediaItemId: number; mediaFileId: number | null })[]; missing: (Entry & { mediaItemId?: number })[];
    unknown: (Entry & { reason?: string; mediaItemId?: number })[]; ambiguous: Entry[]; unmatched: Entry[]; alreadyLinked: number; filesUnderUnavailableRoots: number; ignoredCount?: number;
    // True totals. The ambiguous/unmatched lists above are capped for review, so their lengths understate a large library.
    ambiguousCount?: number; unmatchedCount?: number;
    complete: boolean; warnings: string[];
  };
};
type ApplyResult = {
  linked: number; relinked: number; markedMissing: number; markedUnknown: number; markedInaccessible: number; reviewedItems: number;
  complete: boolean; skipped: string[]; automation: { allowed: boolean; reason: string };
};

const PAGE_LIMIT = 200;

/** Links and missing files still ticked. Unticked paths are sent to the server as exclusions. */
function selectedCount(plan: Plan, unchecked: Set<string>) {
  return plan.plan.links.filter((l) => !unchecked.has(l.path)).length + plan.plan.missing.filter((m) => !unchecked.has(m.path)).length;
}

function stateClass(state: string) {
  return state === "Accessible" ? "ok" : state === "Unknown" ? "muted" : "error";
}

export function LibraryPanel({ showMappings = true }: { showMappings?: boolean } = {}) {
  const [status, setStatus] = useState<Status | null>(null);
  const [plan, setPlan] = useState<Plan | null>(null);
  const [unchecked, setUnchecked] = useState<Set<string>>(new Set());
  const [message, setMessage] = useState<string | null>(null);
  const [result, setResult] = useState<ApplyResult | null>(null);
  const [busy, setBusy] = useState(false);
  const [acknowledge, setAcknowledge] = useState(false);
  const [rootTests, setRootTests] = useState<Record<number, string>>({});

  async function refresh() {
    try {
      setStatus(await api<Status>("GET", "/api/library/status"));
    } catch (e) {
      setMessage((e as Error).message);
    }
  }

  useEffect(() => { void refresh(); }, []);

  async function run(action: () => Promise<void>) {
    setBusy(true);
    setMessage(null);
    try {
      await action();
    } catch (e) {
      setMessage((e as Error).message);
    } finally {
      setBusy(false);
    }
  }

  async function preview() {
    await run(async () => {
      setResult(null);
      const res = await api<Plan>("POST", "/api/library/preview");
      setPlan(res);
      setUnchecked(new Set());
    });
  }

  async function apply() {
    if (!plan) return;
    const count = selectedCount(plan, unchecked);
    const prompt = count === 0
      ? `Record that you reviewed the ${plan.plan.unmatchedCount ?? plan.plan.unmatched.length} unmatched file(s)? Nothing will be linked, and no files will be moved, renamed, copied, linked or deleted.`
      : `Apply ${count} change(s) to OneArr's database? No files will be moved, renamed, copied, linked or deleted.`;
    if (!confirm(prompt)) return;
    await run(async () => {
      const res = await api<ApplyResult>("POST", `/api/library/plans/${plan.planId}/apply`, { excludePaths: [...unchecked], acknowledgeUnmatched: acknowledge });
      setAcknowledge(false);
      setResult(res);
      setPlan(null);
      await refresh();
    });
  }

  function toggle(path: string) {
    const next = new Set(unchecked);
    if (next.has(path)) next.delete(path);
    else next.add(path);
    setUnchecked(next);
  }

  if (!status) return <div className="card"><h2>Library</h2>{message && <p className="error">{message}</p>}</div>;

  const automationOk = status.automation.allowed;

  return (
    <>
      <div className="card">
        <h2>Automatic grabbing</h2>
        <p className={automationOk ? "ok" : "error"}>
          {automationOk ? "Ready. " : "Paused. "}{status.automation.reason}
        </p>
      </div>

      <div className="card">
        <h2>Library folders</h2>
        <p className="muted">Folders OneArr scans for existing media. Removing a folder only removes OneArr's record of it. Nothing on disk is touched.</p>
        {status.roots.length === 0 && <p className="muted">No folders yet.</p>}
        <ul>
          {status.roots.map((r) => (
            <li key={r.id} className="row spread">
              <span>
                <strong>{r.mediaType === "Movie" ? "Movies" : "Series"}</strong> <code>{r.path}</code>{r.label ? ` (${r.label})` : ""}
                <br />
                <span className={stateClass(r.lastState)}>{r.lastState}{r.lastMessage ? `: ${r.lastMessage}` : ""}</span>
                <span className="muted">{r.lastSuccessfulScanUtc ? ` · last applied ${new Date(r.lastSuccessfulScanUtc).toLocaleString()}` : " · not scanned yet"}</span>
              </span>
              <span className="row">
                <button className="small" disabled={busy} onClick={() => run(async () => { const res = await api<{ state: string; message: string | null }>("POST", `/api/library/roots/${r.id}/test`); setRootTests((t) => ({ ...t, [r.id]: `${res.state}${res.message ? `: ${res.message}` : ""}` })); })}>Test folder</button>
                <button className="small danger" disabled={busy} onClick={() => run(async () => { await api("DELETE", `/api/library/roots/${r.id}`); await refresh(); })}>Remove</button>
              </span>
              {rootTests[r.id] && <span className="muted">Test: {rootTests[r.id]}</span>}
            </li>
          ))}
        </ul>
        <AddRootForm windows={status.windows} disabled={busy} onAdded={() => run(refresh)} />
      </div>

      {showMappings && <MappingsForm mappings={status.mappings} windows={status.windows} disabled={busy} onSaved={() => run(refresh)} />}

      <div className="card">
        <h2>Scan and link existing media</h2>
        <p className="muted">
          Preview reads your library folders and compares them with the catalog. It changes nothing. Applying updates OneArr's database only:
          files are never moved, renamed, copied, linked or deleted.
        </p>
        <button className="primary" disabled={busy || status.roots.length === 0} onClick={preview}>Preview scan</button>
        {status.roots.length === 0 && <span className="muted"> Add a library folder first.</span>}
        {message && <p className="error">{message}</p>}
        {result && (
          <div>
            <p className={result.complete ? "ok" : "error"}>
              Applied: {result.linked} linked, {result.relinked} relinked, {result.markedMissing} marked missing, {result.markedUnknown} unknown, {result.markedInaccessible} inaccessible.
              {result.complete ? ` ${result.reviewedItems} catalog entries reviewed.` : " The scan was incomplete, so no catalog entries were reviewed."}
            </p>
            <p className={result.automation.allowed ? "ok" : "error"}>Automatic grabbing: {result.automation.reason}</p>
            {result.skipped.length > 0 && <ul>{result.skipped.map((s, i) => <li key={i} className="muted">{s}</li>)}</ul>}
          </div>
        )}
        {plan && <PlanView plan={plan} unchecked={unchecked} onToggle={toggle} busy={busy} onApply={apply} acknowledge={acknowledge} onAcknowledge={setAcknowledge} roots={status.roots} onRescan={preview} />}
      </div>
    </>
  );
}

function PlanView({ plan, unchecked, onToggle, busy, onApply, acknowledge, onAcknowledge, roots, onRescan }: {
  plan: Plan; unchecked: Set<string>; onToggle: (path: string) => void; busy: boolean; onApply: () => void;
  acknowledge: boolean; onAcknowledge: (value: boolean) => void; roots: Root[]; onRescan: () => void;
}) {
  const p = plan.plan;
  const selected = selectedCount(plan, unchecked);
  const ambiguousCount = p.ambiguousCount ?? p.ambiguous.length;
  const unmatchedCount = p.unmatchedCount ?? p.unmatched.length;
  const [titles, setTitles] = useState<Record<number, string>>({});
  useEffect(() => {
    (async () => {
      try {
        const movies = await api<{ id: number; title: string }[]>("GET", "/api/media?type=movie");
        const series = await api<{ id: number; title: string }[]>("GET", "/api/media?type=series");
        setTitles(Object.fromEntries([...movies, ...series].map((m) => [m.id, m.title])));
      } catch { /* titles are context only; the plan is still usable without them */ }
    })();
  }, [plan.planId]);
  const titleFor = (id?: number) => (id !== undefined && titles[id] ? titles[id] : undefined);
  const [ignored, setIgnored] = useState<Set<string>>(new Set());
  const [ignoreMessage, setIgnoreMessage] = useState<string | null>(null);
  async function ignore(paths: string[]) {
    try {
      const res = await api<{ message: string }>("POST", "/api/library/ignores", { paths });
      setIgnored((prev) => new Set([...prev, ...paths]));
      setIgnoreMessage(res.message);
    } catch (e) { setIgnoreMessage((e as Error).message); }
  }
  return (
    <div style={{ marginTop: ".75rem" }}>
      <p>
        <strong>{p.links.length}</strong> to link · <strong>{p.missing.length}</strong> to mark missing · {p.alreadyLinked} already linked ·{" "}
        {ambiguousCount} ambiguous · {unmatchedCount} unmatched
        {(p.ignoredCount ?? 0) > 0 && <> · {p.ignoredCount} extras or ignored (skipped)</>}
        {p.filesUnderUnavailableRoots > 0 && <> · {p.filesUnderUnavailableRoots} under unavailable folders (left unchanged)</>}
      </p>
      {/* Bulk import first: on a fresh install everything is unmatched, and burying this under
          hundreds of listed files left the acknowledgement at the bottom as the only visible
          action — which links nothing. */}
      {unmatchedCount > 0 && <BulkCatalogPanel onRescan={onRescan} />}
      {p.warnings.map((w, i) => <p key={i} className="muted">{w}</p>)}
      {p.roots.map((r) => r.state !== "Accessible" && <p key={r.id} className="error">{r.path}: {r.message}</p>)}
      {p.roots.map((r) => r.state === "Accessible" && !r.complete && (
        <p key={r.id} className="error">{r.path} was only partly read ({r.incompleteReason}). Files there are not treated as missing, and automatic grabbing waits for a complete scan.</p>
      ))}
      {!p.complete && <p className="error">This scan is incomplete, so applying it will not review catalog entries or allow automatic grabbing.</p>}

      {p.links.length > 0 && (
        <>
          <h2>Will link</h2>
          <div className="table-wrap"><table>
            <thead><tr><th /><th>File</th><th>Size</th><th>Resolution</th><th>Matched by</th></tr></thead>
            <tbody>{p.links.slice(0, PAGE_LIMIT).map((l) => (
              <tr key={l.path}><td><input type="checkbox" aria-label={`Link ${l.path}`} checked={!unchecked.has(l.path)} onChange={() => onToggle(l.path)} /></td><td><strong>{titleFor(l.mediaItemId) ?? "Unknown title"}</strong><br /><span className="muted">{l.path}</span></td><td>{formatBytes(l.sizeBytes)}</td><td>{l.resolution ? `${l.resolution}p` : "—"}</td><td>{l.method}{l.mediaFileId ? " (update)" : ""}</td></tr>
            ))}</tbody>
          </table></div>
        </>
      )}

      {p.unknown.length > 0 && (
        <>
          <h2>Status unknown (left as it was)</h2>
          <p className="muted">The disk could not confirm these files either way. They keep their current availability, and their items are not grabbed again until a scan can read them.</p>
          <ul>{p.unknown.slice(0, PAGE_LIMIT).map((u) => <li key={u.path}>{titleFor(u.mediaItemId) && <strong>{titleFor(u.mediaItemId)}: </strong>}<span className="muted">{u.path}</span> — {u.reason}</li>)}</ul>
        </>
      )}

      {p.missing.length > 0 && (
        <>
          <h2>Confirmed missing</h2>
          <p className="muted">These files are gone from an online folder. Their items will show as wanted again.</p>
          <ul>{p.missing.slice(0, PAGE_LIMIT).map((m) => (
            <li key={m.path}><label className="inline"><input type="checkbox" checked={!unchecked.has(m.path)} onChange={() => onToggle(m.path)} /> {titleFor(m.mediaItemId) && <strong>{titleFor(m.mediaItemId)}: </strong>}<span className="muted">{m.path}</span></label></li>
          ))}</ul>
        </>
      )}

      {p.ambiguous.length > 0 && (
        <>
          <h2>Ambiguous (not linked)</h2>
          <ul>{p.ambiguous.slice(0, PAGE_LIMIT).map((a) => <li key={a.path}><span className="muted">{a.path}</span> — {a.reason}{a.candidateIds && a.candidateIds.length > 0 ? ` Possible matches: ${a.candidateIds.map((id) => titles[id] ?? `#${id}`).join(", ")}` : ""}</li>)}</ul>
        </>
      )}
      {unmatchedCount > 0 && (
        <>
          <h2>Unmatched (not linked)</h2>
          <ul>{p.unmatched.slice(0, PAGE_LIMIT).map((u) => (
            <li key={u.path} className="row spread">
              <span><span className="muted">{u.path}</span> — {u.reason}</span>
              <span className="row">
                {u.suggestedTitle && <AddFromUnmatched entry={u} roots={roots} />}
                <button className="small" disabled={ignored.has(u.path)} onClick={() => ignore([u.path])}>{ignored.has(u.path) ? "Ignored" : "Ignore"}</button>
              </span>
            </li>
          ))}</ul>
          {unmatchedCount > PAGE_LIMIT && <p className="muted">Showing the first {PAGE_LIMIT} of {unmatchedCount}.</p>}
          <button className="small" onClick={() => ignore(p.unmatched.slice(0, PAGE_LIMIT).map((u) => u.path))}>Ignore all listed</button>
          {ignoreMessage && <p className="muted">{ignoreMessage}</p>}
          <p className="muted">Ignored files are skipped by every later scan: not matched, not linked, not counted. Nothing on disk changes. Extras in Plex-style folders (Featurettes, Trailers, Behind The Scenes…) are skipped automatically.</p>
        </>
      )}

      {unmatchedCount > 0 && (
        <label className="inline" style={{ marginBottom: ".5rem" }}>
          <input type="checkbox" checked={acknowledge} onChange={(e) => onAcknowledge(e.target.checked)} />
          {" "}I have reviewed the {unmatchedCount} unmatched file(s). They are not in the catalog. Automatic grabbing stays paused until this is acknowledged.
        </label>
      )}
      {/* Acknowledging unmatched files is itself an apply, even when nothing links or goes missing.
          Gating on selected alone dead-ends a fresh catalog: every file unmatched, Apply 0 forever. */}
      <div><button className="primary" disabled={busy || (selected === 0 && !acknowledge)} onClick={onApply}>{selected === 0 && acknowledge ? "Apply acknowledgement (0 changes)" : `Apply ${selected} change(s)`}</button></div>
    </div>
  );
}

type BulkCandidate = { providerId: string; title: string; year: number | null; overview?: string | null; posterPath?: string | null };
type BulkGroup = {
  mediaType: string; title: string | null; year: number | null; rootFolder: string; fileCount: number;
  samplePath: string; tmdbId: string | null; candidates: BulkCandidate[]; preselectedProviderId: string | null; error: string | null;
};
type BulkPreview = {
  groups: BulkGroup[]; unmatchedFileCount: number; unidentifiableCount: number;
  unidentifiableSamples: { path: string; reason: string }[];
};
type BulkApplyResult = {
  added: number; existing: number; failed: number; addedTitles: string[]; existingTitles: string[];
  failures: { mediaType: string; providerId: string; reason: string }[];
};

/**
 * Builds catalog entries from every unmatched file, grouped by parsed title. Preselection is a
 * suggestion the operator reviews: exact matches, the popular exact-title show when the folder
 * has no year, and clear fuzzy matches arrive chosen; everything else starts on Skip. Creating
 * entries touches no files and links nothing by itself — the scan preview refreshes right after,
 * and applying that preview does the linking.
 */
function BulkCatalogPanel({ onRescan }: { onRescan: () => void }) {
  const [preview, setPreview] = useState<BulkPreview | null>(null);
  const [choices, setChoices] = useState<Record<number, string>>({});
  const [monitored, setMonitored] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [result, setResult] = useState<BulkApplyResult | null>(null);

  async function load() {
    setBusy(true);
    setError(null);
    setResult(null);
    try {
      const res = await api<BulkPreview>("POST", "/api/library/unmatched/preview");
      setPreview(res);
      setChoices(Object.fromEntries(res.groups.map((g, i) => [i, g.preselectedProviderId ?? ""])));
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }

  const selected = preview ? preview.groups.filter((_, i) => choices[i]).length : 0;

  async function apply() {
    if (!preview || selected === 0) return;
    if (!confirm(`Create ${selected} catalog entr${selected === 1 ? "y" : "ies"}${monitored ? ", monitored" : ", unmonitored"}? No files will be moved, renamed, copied or deleted. A scan preview runs right after so you can apply the linking.`)) return;
    setBusy(true);
    setError(null);
    try {
      const selections = preview.groups
        .map((g, i) => ({ g, providerId: choices[i] }))
        .filter((s) => s.providerId)
        // samplePath lets the backend stamp the group's title folder on the entry, so the
        // rescan links its files even when the folder spelling differs from the catalog title.
        .map((s) => ({ type: s.g.mediaType.toLowerCase(), providerId: s.providerId, rootFolder: s.g.rootFolder, samplePath: s.g.samplePath }));
      setResult(await api<BulkApplyResult>("POST", "/api/library/unmatched/apply", { selections, monitored }));
      onRescan();
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  }

  if (!preview) {
    return (
      <div style={{ marginBottom: ".75rem" }}>
        <p className="muted">
          The scan only links files to catalog entries that already exist. On a fresh install, build the catalog
          from these files instead of adding titles one at a time.
        </p>
        <button className="primary" disabled={busy} onClick={load}>{busy ? "Grouping unmatched files…" : "Build catalog from unmatched files"}</button>
        {error && <p className="error">{error}</p>}
      </div>
    );
  }

  return (
    <div style={{ marginBottom: ".75rem" }}>
      <p>
        <strong>{preview.groups.length}</strong> title(s) from {preview.unmatchedFileCount} unmatched file(s).
        Likely matches are preselected for you to review; anything unclear is set to Skip. Nothing is created until you confirm below.
      </p>
      {preview.unidentifiableCount > 0 && (
        <div>
          <p className="muted">{preview.unidentifiableCount} file(s) cannot be identified from their path and will not be imported:</p>
          <ul>{preview.unidentifiableSamples.map((s) => <li key={s.path}><span className="muted">{s.path}</span> — {s.reason}</li>)}</ul>
        </div>
      )}
      <ul>
        {preview.groups.map((g, i) => {
          const label = g.title ?? (g.tmdbId ? `TMDb ${g.tmdbId}` : "Unknown title");
          return (
            <li key={`${g.mediaType}|${g.rootFolder}|${g.tmdbId ?? label}|${g.year ?? ""}`} className="row spread">
              <span>
                <strong>{label}</strong>{g.year ? ` (${g.year})` : ""} <span className="muted">{g.mediaType === "Series" ? "Series" : "Movie"} · {g.fileCount} file(s) · {g.rootFolder}</span>
                {g.tmdbId && <span className="muted"> · TMDb id in path</span>}
                <br /><span className="muted">{g.samplePath}</span>
                {g.error && <><br /><span className="error">{g.error}</span></>}
              </span>
              <select aria-label={`Match for ${label}`} value={choices[i] ?? ""} disabled={busy}
                onChange={(e) => setChoices((c) => ({ ...c, [i]: e.target.value }))}>
                <option value="">Skip</option>
                {g.candidates.map((c) => (
                  <option key={c.providerId} value={c.providerId}>{c.title}{c.year ? ` (${c.year})` : ""} — TMDb {c.providerId}</option>
                ))}
              </select>
            </li>
          );
        })}
      </ul>
      <label className="inline" style={{ marginBottom: ".5rem" }}>
        <input type="checkbox" checked={monitored} onChange={(e) => setMonitored(e.target.checked)} />
        {" "}Monitor created entries
      </label>
      <div className="row">
        <button className="primary" disabled={busy || selected === 0} onClick={apply}>
          Create {selected} catalog entr{selected === 1 ? "y" : "ies"}
        </button>
        <button className="small" disabled={busy} onClick={load}>Reload groups</button>
      </div>
      {error && <p className="error">{error}</p>}
      {result && (
        <div>
          <p className={result.failed > 0 ? "error" : "ok"}>
            Added {result.added}, already in the catalog {result.existing}, failed {result.failed}.
          </p>
          {result.failures.length > 0 && (
            <ul>{result.failures.map((f, i) => <li key={i} className="muted">{f.mediaType} TMDb {f.providerId}: {f.reason}</li>)}</ul>
          )}
          <p className="muted">Catalog entries only — no files were touched. The scan preview below has been refreshed; apply it to link the files.</p>
          <button className="primary" disabled={busy} onClick={onRescan}>Run scan preview again</button>
        </div>
      )}
    </div>
  );
}

function AddRootForm({ windows, disabled, onAdded }: { windows: boolean; disabled: boolean; onAdded: () => void }) {
  const [type, setType] = useState<"movie" | "series">("movie");
  const [path, setPath] = useState("");
  const [label, setLabel] = useState("");
  const [err, setErr] = useState<string | null>(null);
  const example = windows ? "D:\\Media\\Movies" : "/data/media/movies";

  async function submit(e: FormEvent) {
    e.preventDefault();
    setErr(null);
    try {
      await api("POST", "/api/library/roots", { type, path, label });
      setPath("");
      setLabel("");
      onAdded();
    } catch (x) {
      setErr((x as Error).message);
    }
  }

  return (
    <form className="row" onSubmit={submit}>
      <select aria-label="Library type" value={type} onChange={(e) => setType(e.target.value as "movie" | "series")}>
        <option value="movie">Movies</option>
        <option value="series">Series</option>
      </select>
      <input aria-label="Library folder" value={path} onChange={(e) => setPath(e.target.value)} placeholder={windows ? "D:\\Media\\Movies or \\\\nas\\media\\movies" : example} required style={{ minWidth: 260 }} />
      <input aria-label="Folder label" value={label} onChange={(e) => setLabel(e.target.value)} placeholder="Label (optional)" />
      <button className="small" type="submit" disabled={disabled}>Add folder</button>
      {err && <span className="error">{err}</span>}
    </form>
  );
}

type Suggestions = { suggestions: { mediaType: string; sourcePrefix: string; count: number }[]; entriesWithoutLegacyPath: number };

function MappingsForm({ mappings, windows, disabled, onSaved }: { mappings: Mapping[]; windows: boolean; disabled: boolean; onSaved: () => void }) {
  const [rows, setRows] = useState<Mapping[]>(mappings);
  const [err, setErr] = useState<string | null>(null);
  const [suggested, setSuggested] = useState<Suggestions | null>(null);
  useEffect(() => setRows(mappings), [mappings]);
  useEffect(() => {
    api<Suggestions>("GET", "/api/library/mapping-suggestions").then(setSuggested).catch(() => setSuggested(null));
  }, [mappings]);

  async function save() {
    setErr(null);
    try {
      await api("PUT", "/api/library/mappings", rows.map((r) => ({ type: r.mediaType === "Series" ? "series" : "movie", sourcePrefix: r.sourcePrefix, targetPrefix: r.targetPrefix })));
      onSaved();
    } catch (x) {
      setErr((x as Error).message);
    }
  }

  return (
    <div className="card">
      <h2>Path mappings</h2>
      <p className="muted">
        Sonarr and Radarr store paths as they see them, often Linux container paths such as /data/media/movies. Map each one to the matching folder on this PC.
        OneArr never uses a stored Linux path directly on Windows.
      </p>
      {suggested && suggested.suggestions.length > 0 && (
        <div style={{ marginBottom: ".75rem" }}>
          <p className="muted">Found in your stored paths. Choose the matching folder on this PC:</p>
          <ul>
            {suggested.suggestions.map((g) => (
              <li key={`${g.mediaType}${g.sourcePrefix}`} className="row spread">
                <span><code>{g.sourcePrefix}</code> <span className="muted">{g.count} {g.mediaType === "Series" ? "series" : "movies"}</span></span>
                <button className="small" disabled={rows.some((r) => r.sourcePrefix === g.sourcePrefix)}
                  onClick={() => setRows([...rows, { mediaType: g.mediaType, sourcePrefix: g.sourcePrefix, targetPrefix: "" }])}>Add mapping</button>
              </li>
            ))}
          </ul>
        </div>
      )}
      {suggested && suggested.entriesWithoutLegacyPath > 0 && (
        <p className="muted">
          {suggested.entriesWithoutLegacyPath} entries have no stored original path. Run the Radarr or Sonarr migration again to store them.
          Re-importing keeps your existing edits and does not create duplicates.
        </p>
      )}
      {rows.map((r, i) => (
        <div key={i} className="row" style={{ marginBottom: ".5rem" }}>
          <select aria-label="Mapping type" value={r.mediaType === "Series" ? "series" : "movie"} onChange={(e) => setRows(rows.map((x, j) => j === i ? { ...x, mediaType: e.target.value === "series" ? "Series" : "Movie" } : x))}>
            <option value="movie">Movies</option>
            <option value="series">Series</option>
          </select>
          <input aria-label="Source path" placeholder="/data/media/movies" value={r.sourcePrefix} onChange={(e) => setRows(rows.map((x, j) => j === i ? { ...x, sourcePrefix: e.target.value } : x))} style={{ minWidth: 200 }} />
          <span>→</span>
          <input aria-label="This PC path" placeholder={windows ? "D:\\Media\\Movies" : "/mnt/media/movies"} value={r.targetPrefix} onChange={(e) => setRows(rows.map((x, j) => j === i ? { ...x, targetPrefix: e.target.value } : x))} style={{ minWidth: 200 }} />
          <button className="small danger" onClick={() => setRows(rows.filter((_, j) => j !== i))}>Remove</button>
        </div>
      ))}
      <div className="row">
        <button className="small" onClick={() => setRows([...rows, { mediaType: "Movie", sourcePrefix: "", targetPrefix: "" }])}>Add mapping</button>
        <button className="small primary" disabled={disabled} onClick={save}>Save mappings</button>
        {err && <span className="error">{err}</span>}
      </div>
    </div>
  );
}

/** Moves catalog entries to another root folder. It changes OneArr's record only; files on disk are not moved. */
export function RootFolderTool({ kind, onChanged }: { kind: "movie" | "series"; onChanged: () => void }) {
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [message, setMessage] = useState<string | null>(null);
  const [folders, setFolders] = useState<{ rootFolder: string; count: number }[]>([]);

  useEffect(() => {
    api<Suggestions & { rootFolders: { rootFolder: string; count: number }[] }>("GET", "/api/library/mapping-suggestions")
      .then((res) => setFolders(res.rootFolders))
      .catch(() => setFolders([]));
  }, []);

  async function change() {
    setMessage(null);
    if (!confirm(`Change the root folder for matching ${kind === "movie" ? "movies" : "series"} to "${to}"? Files on disk are not moved.`)) return;
    try {
      const res = await api<{ updated: number }>("POST", "/api/media/root-folder", { mediaType: kind, fromRootFolder: from, toRootFolder: to, ids: null });
      setMessage(`Updated ${res.updated} entr${res.updated === 1 ? "y" : "ies"}.`);
      onChanged();
    } catch (x) {
      setMessage((x as Error).message);
    }
  }

  return (
    <details className="card">
      <summary>Change root folder in bulk</summary>
      <p className="muted">Choose the current root folder, then the new one. Only where future downloads go changes. Existing files are not moved.</p>
      <div className="row">
        <input aria-label="Current root folder" list={`roots-${kind}`} value={from} onChange={(e) => setFrom(e.target.value)} placeholder="Current folder, e.g. /data/media/movies" style={{ minWidth: 220 }} />
        <datalist id={`roots-${kind}`}>{folders.map((f) => <option key={f.rootFolder} value={f.rootFolder}>{f.count}</option>)}</datalist>
        <span>→</span>
        <input aria-label="New root folder" value={to} onChange={(e) => setTo(e.target.value)} placeholder="New folder, e.g. D:\\Media\\Movies" style={{ minWidth: 220 }} />
        <button className="small primary" disabled={!from.trim() || !to.trim()} onClick={change}>Change root folder</button>
      </div>
      {message && <p className="muted">{message}</p>}
    </details>
  );
}

/** Adds a catalog entry for an unmatched file, so its episodes or movie can be linked on the next scan. Files are never touched. */
function AddFromUnmatched({ entry, roots }: { entry: Entry; roots: Root[] }) {
  const type = entry.mediaType === "Series" ? "series" : "movie";
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState(entry.suggestedTitle ?? "");
  const [results, setResults] = useState<MetadataResult[]>([]);
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const root = roots.find((r) => r.mediaType.toLowerCase() === type && entry.path.toLowerCase().startsWith(r.path.toLowerCase()));

  async function search() {
    setMessage(null);
    try {
      setResults(await api<MetadataResult[]>("GET", `/api/metadata/search?type=${type}&q=${encodeURIComponent(query)}`));
    } catch (e) { setMessage((e as Error).message); }
  }

  async function add(r: MetadataResult) {
    if (!root) { setMessage("No library folder of this type contains this file. Add its folder first."); return; }
    setBusy(true);
    setMessage(null);
    try {
      const profiles = await api<QualityProfile[]>("GET", "/api/quality-profiles");
      if (profiles.length === 0) throw new Error("Create a quality profile in Settings first");
      await api("POST", "/api/media", { type, providerId: r.providerId, qualityProfileId: profiles[0].id, rootFolder: root.path, monitored: true, seasons: null, allSeasons: true });
      setMessage(`Added ${r.title}. Run Preview scan again to link its files.`);
      setResults([]);
    } catch (e) { setMessage((e as Error).message); }
    finally { setBusy(false); }
  }

  if (!open) return <button className="small" onClick={() => { setOpen(true); void search(); }}>Find on TMDb</button>;
  return (
    <div style={{ width: "100%" }}>
      <div className="row">
        <input aria-label="Search TMDb for unmatched file" value={query} onChange={(e) => setQuery(e.target.value)} style={{ minWidth: 220 }} />
        <button className="small" onClick={search}>Search</button>
        <button className="small" onClick={() => setOpen(false)}>Close</button>
      </div>
      {results.length > 0 && <ul>{results.map((r) => (
        <li key={r.providerId} className="row spread">
          <span>{r.title}{r.year ? ` (${r.year})` : ""} <span className="muted">TMDb {r.providerId}</span></span>
          <button className="small primary" disabled={busy} onClick={() => add(r)}>Add to catalog</button>
        </li>
      ))}</ul>}
      {message && <p className="muted">{message}</p>}
    </div>
  );
}
