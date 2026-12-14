import { useEffect, useState } from "react";
import { api, type ConnectionTestResult, type DownloadClient, type Indexer, type QualityProfile, type SettingsData } from "./api";
import { TrackerCatalog } from "./tracker-catalog";
import { ErrorLine, useLoad } from "./common";
import { LibraryPanel, RootFolderTool } from "./library";
import { Migration } from "./migration";
import { LogsSection } from "./logs";
import { BackupSection } from "./backup";
import { ProbingSection } from "./probing";
import { ReencoderSettingsSection } from "./reencoder";

// Settings, reorganised Sonarr/Radarr-style: an overview, a persistent sidebar with expandable
// categories, and one section at a time. Only features OneArr actually supports are shown — nothing
// here is decorative, and nothing implies an unimplemented Sonarr feature.

type SectionId = "overview" | "media" | "profiles" | "indexers" | "clients" | "metadata" | "automation" | "migration" | "backup" | "probing" | "reencoder" | "general" | "logs" | "ui";

interface Subsection { id: string; label: string; advanced?: boolean }
interface Category { id: SectionId; label: string; description: string; subsections: Subsection[] }

const CATEGORIES: Category[] = [
  { id: "media", label: "Media Management", description: "Root folders, default folders per media type, library folders, path mappings, bulk root-folder changes, and library scanning with scan review.", subsections: [
    { id: "media-defaults", label: "Default root folders" },
    { id: "media-paths", label: "Import paths" },
    { id: "media-naming", label: "Naming preview" },
    { id: "media-bulk", label: "Bulk root folders" },
    { id: "media-library", label: "Library folders & scan" },
    { id: "media-mappings", label: "Path mappings", advanced: true },
  ] },
  { id: "profiles", label: "Profiles", description: "Quality profiles and the default profile used for new movies and series.", subsections: [
    { id: "profiles-list", label: "Quality profiles" },
    { id: "profiles-defaults", label: "Default profiles" },
  ] },
  { id: "indexers", label: "Indexers", description: "Torznab / Newznab indexers, their priorities and media types, and their connection tests.", subsections: [
    { id: "indexers-list", label: "Indexers" },
  ] },
  { id: "clients", label: "Download Clients", description: "qBittorrent clients, their categories, and connection tests.", subsections: [
    { id: "clients-list", label: "Download clients" },
  ] },
  { id: "metadata", label: "Metadata", description: "TMDb configuration and its connection test.", subsections: [
    { id: "metadata-tmdb", label: "TMDb" },
    { id: "metadata-tests", label: "Connection tests", advanced: true },
  ] },
  { id: "automation", label: "Automation", description: "Independent automatic grabbing and completed-download importing controls.", subsections: [
    { id: "automation-status", label: "Automation status" },
    { id: "automation-toggle", label: "Automatic grabbing" },
    { id: "automation-import", label: "Completed-download importing" },
    { id: "automation-notify", label: "Notifications" },
  ] },
  { id: "migration", label: "Migration", description: "Sonarr/Radarr import previews and monitoring synchronisation, with the preview-required Apply safety mechanism.", subsections: [
    { id: "migration-import", label: "Import preview" },
    { id: "migration-sync", label: "Monitoring sync" },
  ] },
  { id: "backup", label: "Backup & Restore", description: "Database and settings backups (secrets excluded by default, or passphrase-encrypted in full), scheduled backups with retention, and a previewed restore that applies on restart.", subsections: [
    { id: "backup-create", label: "Create backup" },
    { id: "backup-list", label: "Backups" },
    { id: "backup-schedule", label: "Scheduled backups" },
    { id: "backup-restore", label: "Restore" },
  ] },
  { id: "probing", label: "Media Probing", description: "ffmpeg/ffprobe detection and download, probing library files for codec, duration and tracks, the backfill for existing files, and probe failures.", subsections: [
    { id: "probing-ffmpeg", label: "ffmpeg & ffprobe" },
    { id: "probing-backfill", label: "Probe library files" },
    { id: "probing-failures", label: "Probe failures" },
  ] },
  { id: "reencoder", label: "Re-encoder", description: "Encoder capability for shrinking oversized files to HEVC/AV1: what this ffmpeg lists, test encodes proving hardware actually works, and the auto encoder choice. The rule, preview and queue are on the Re-encoder page.", subsections: [
    { id: "reencoder-encoders", label: "Encoders" },
  ] },
  { id: "general", label: "General", description: "Application and server settings, including security.", subsections: [
    { id: "general-app", label: "Application" },
    { id: "general-security", label: "Security" },
  ] },
  { id: "logs", label: "Logs & Diagnostics", description: "Recent warnings and errors, failed scheduled tasks, the tray's log files, and a diagnostics file to share.", subsections: [
    { id: "logs-download", label: "Diagnostics download" },
    { id: "logs-recent", label: "Recent log messages" },
    { id: "logs-tasks", label: "Failed scheduled tasks" },
    { id: "logs-files", label: "Log files" },
  ] },
  { id: "ui", label: "UI", description: "Display preferences: the default Posters/List view and the advanced-settings toggle.", subsections: [
    { id: "ui-view", label: "Default view" },
    { id: "ui-theme", label: "Theme" },
  ] },
];

function scrollToSubsection(id: string) {
  const el = document.getElementById(id);
  if (el && typeof (el as HTMLElement).scrollIntoView === "function") (el as HTMLElement).scrollIntoView();
}

export function Settings({ initialSection }: { initialSection?: string }) {
  const initial: SectionId = CATEGORIES.some((c) => c.id === initialSection) ? (initialSection as SectionId) : "overview";
  const [section, setSection] = useState<SectionId>(initial);
  const [expanded, setExpanded] = useState<Set<SectionId>>(new Set([initial === "overview" ? "media" : initial]));
  const [advanced, setAdvanced] = useState<boolean>(() => {
    try { return localStorage.getItem("onearr.advanced") !== "false"; } catch { return true; }
  });

  function setAdvancedMode(v: boolean) {
    setAdvanced(v);
    try { localStorage.setItem("onearr.advanced", String(v)); } catch { /* best-effort */ }
  }

  function openSection(id: SectionId) {
    setSection(id);
    setExpanded((prev) => new Set(prev).add(id));
  }

  function toggleExpanded(id: SectionId) {
    setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id); else next.add(id);
      return next;
    });
  }

  return (
    <div className="settings-shell">
      <aside className="settings-sidebar" aria-label="Settings">
        <button className={section === "overview" ? "nav active" : "nav"} aria-current={section === "overview" ? "page" : undefined} onClick={() => setSection("overview")}>Settings overview</button>
        {CATEGORIES.map((cat) => (
          <div key={cat.id}>
            <div className="row" style={{ gap: ".25rem" }}>
              <button className={section === cat.id ? "nav active" : "nav"} style={{ flex: 1 }} aria-current={section === cat.id ? "page" : undefined} aria-expanded={expanded.has(cat.id)} onClick={() => openSection(cat.id)}>{cat.label}</button>
              <button className="small" aria-label={`${expanded.has(cat.id) ? "Collapse" : "Expand"} ${cat.label}`} onClick={() => toggleExpanded(cat.id)}>{expanded.has(cat.id) ? "▾" : "▸"}</button>
            </div>
            {expanded.has(cat.id) && cat.subsections.filter((s) => advanced || !s.advanced).map((sub) => (
              <button key={sub.id} className="nav sub" onClick={() => { openSection(cat.id); setTimeout(() => scrollToSubsection(sub.id), 0); }}>{sub.label}</button>
            ))}
          </div>
        ))}
        <button className="nav" aria-pressed={advanced} onClick={() => setAdvancedMode(!advanced)}>{advanced ? "Hide Advanced" : "Show Advanced"}</button>
        {!advanced && <p className="muted">Advanced items (path mappings, metadata connection tests) are hidden.</p>}
      </aside>
      <div className="settings-content">
        {section === "overview" && <Overview advanced={advanced} />}
        {section === "media" && <MediaSection advanced={advanced} />}
        {section === "profiles" && <ProfilesSection />}
        {section === "indexers" && <IndexersSection />}
        {section === "clients" && <ClientsSection />}
        {section === "metadata" && <MetadataSection advanced={advanced} />}
        {section === "automation" && <AutomationSection />}
        {section === "migration" && <div id="migration-import"><Migration /></div>}
        {section === "backup" && <BackupSection />}
        {section === "probing" && <ProbingSection />}
        {section === "reencoder" && <ReencoderSettingsSection />}
        {section === "general" && <GeneralSection />}
        {section === "logs" && <LogsSection />}
        {section === "ui" && <UiSection advanced={advanced} onAdvanced={setAdvancedMode} />}
      </div>
    </div>
  );
}

// The overview is orientation, not navigation: it says what each category contains, and the
// sidebar is the one way to open a category. The old per-card "Open" buttons duplicated the
// sidebar exactly, giving three paths (app sidebar, settings sidebar, overview buttons) to
// the same page. Categories stay discoverable here; opening one happens in the sidebar.
function Overview({ advanced }: { advanced: boolean }) {
  return (
    <>
      <h2>Settings</h2>
      <p className="muted">OneArr's configuration, organised like Sonarr and Radarr. Choose a category in the sidebar to change it; the poster library itself is unchanged.</p>
      {!advanced && <p className="muted">Advanced items (path mappings, connection tests) are hidden. Use Show Advanced in the sidebar to reveal them.</p>}
      <div className="grid settings-overview-grid">
        {CATEGORIES.map((cat) => (
          <div key={cat.id} className="card" style={{ marginBottom: 0 }}>
            <h2>{cat.label}</h2>
            <p className="muted">{cat.description}</p>
            <ul className="settings-overview-list">
              {cat.subsections.filter((s) => advanced || !s.advanced).map((s) => <li key={s.id}>{s.label}</li>)}
            </ul>
          </div>
        ))}
      </div>
    </>
  );
}

async function saveSettings(body: Record<string, unknown>, setMessage: (m: string | null) => void, reload?: () => void) {
  setMessage(null);
  try {
    await api("PUT", "/api/settings", body);
    setMessage("Saved");
    reload?.();
  } catch (e) {
    setMessage((e as Error).message);
  }
}

function MediaSection({ advanced }: { advanced: boolean }) {
  const { data, error, reload } = useLoad<SettingsData>("/api/settings");
  return (
    <>
      <h2>Media Management</h2>
      <ErrorLine message={error} />
      {data && (
        <>
          <div id="media-defaults"><DefaultRootsForm data={data} onSaved={reload} /></div>
          <div id="media-paths"><MediaPathsForm data={data} onSaved={reload} /></div>
        </>
      )}
      {data && <div id="media-naming"><NamingPreview data={data} onSaved={reload} /></div>}
      <div id="media-bulk" className="card">
        <h2>Bulk root folders</h2>
        <p className="muted">Change the root folder for many titles at once, per media type. Only where future downloads go changes; existing files are not moved.</p>
        <h3>Movies</h3>
        <RootFolderTool kind="movie" onChanged={() => undefined} />
        <h3>Series</h3>
        <RootFolderTool kind="series" onChanged={() => undefined} />
      </div>
      <div id="media-library"><LibraryPanel showMappings={advanced} /></div>
      {!advanced && <p className="muted" id="media-mappings">Path mappings are an advanced item. Use Show Advanced in the sidebar to reveal them.</p>}
    </>
  );
}

function DefaultRootsForm({ data, onSaved }: { data: SettingsData; onSaved: () => void }) {
  const [movieRoot, setMovieRoot] = useState(data.defaultMovieRoot ?? "");
  const [seriesRoot, setSeriesRoot] = useState(data.defaultSeriesRoot ?? "");
  const [message, setMessage] = useState<string | null>(null);
  return (
    <form className="card" onSubmit={(e) => { e.preventDefault(); void saveSettings({ defaultMovieRoot: movieRoot, defaultSeriesRoot: seriesRoot }, setMessage, onSaved); }}>
      <h2>Default root folders</h2>
      <p className="muted">
        The Add Movie and Add Series dialogs start from these folders, separately per media type — the movie
        default can never become the series default, and neither type ever falls back to the shared media
        root below. Leave one blank and the dialog for that type starts empty instead, so a folder must be
        typed there (the Add button stays disabled until it is). A title's root folder should sit inside the
        media root below, or later imports for it will fail closed. Changing a default never rewrites any
        title already in OneArr.
      </p>
      <label>Default movie root folder
        <input aria-label="Default movie root folder" value={movieRoot} onChange={(e) => setMovieRoot(e.target.value)} placeholder="D:\Media\Movies" />
      </label>
      <label>Default series root folder
        <input aria-label="Default series root folder" value={seriesRoot} onChange={(e) => setSeriesRoot(e.target.value)} placeholder="D:\Media\TV" />
      </label>
      <ErrorLine message={message} />
      <button className="primary" type="submit">Save defaults</button>
    </form>
  );
}

function MediaPathsForm({ data, onSaved }: { data: SettingsData; onSaved: () => void }) {
  const [torrentRoot, setTorrentRoot] = useState(data.torrentRoot ?? "");
  const [mediaRoot, setMediaRoot] = useState(data.mediaRoot ?? "");
  const [recycleBin, setRecycleBin] = useState(data.recycleBin ?? "");
  const [dry, setDry] = useState<boolean>(data.dryRunImport);
  const [message, setMessage] = useState<string | null>(null);
  return (
    <form className="card" onSubmit={(e) => { e.preventDefault(); void saveSettings({ torrentRoot, mediaRoot, recycleBin, dryRunImport: dry }, setMessage, onSaved); }}>
      <h2>Import paths</h2>
      <p className="muted">Where downloads live, the media root that imports must stay inside, and whether imports are dry-run only. The media root is NOT an Add default: it never supplies a folder for a new title.</p>
      <label>Torrent download root (absolute)
        <input aria-label="Torrent download root" value={torrentRoot} onChange={(e) => setTorrentRoot(e.target.value)} placeholder="D:\Downloads\Torrents" />
      </label>
      <label>Media root (imports must stay inside it)
        <input aria-label="Media root (imports)" value={mediaRoot} onChange={(e) => setMediaRoot(e.target.value)} placeholder="D:\Media" />
      </label>
      <label>Recycle bin for upgraded files (optional, same drive as the library)
        <input aria-label="Recycle bin" value={recycleBin} onChange={(e) => setRecycleBin(e.target.value)} placeholder="D:\Media\.recycle" />
      </label>
      <p className="muted">When a quality profile allows upgrades, the file a better release replaces is moved here, never deleted. Empty the folder yourself when you are happy. Leave blank to switch upgrades off.</p>
      <label className="inline"><input type="checkbox" checked={dry} onChange={(e) => setDry(e.target.checked)} /> Imports are dry-run only (recommended until verified)</label>
      <ErrorLine message={message} />
      <button className="primary" type="submit">Save import paths</button>
    </form>
  );
}

function NamingPreview({ data, onSaved }: { data: SettingsData; onSaved: () => void }) {
  const [kind, setKind] = useState<"movie" | "series">("movie");
  const [movieTemplate, setMovieTemplate] = useState(data.movieNamingTemplate ?? "{Title} ({Year}) - {Quality}");
  const [seriesTemplate, setSeriesTemplate] = useState(data.seriesNamingTemplate ?? "{Title} - S{Season:00}E{Episode:00} - {EpisodeTitle} - {Quality}");
  const [rename, setRename] = useState(data.renameOnImport ?? false);
  const [saveBusy, setSaveBusy] = useState(false);
  const [saveMessage, setSaveMessage] = useState<string | null>(null);
  const template = kind === "movie" ? movieTemplate : seriesTemplate;
  const setTemplate = (next: string) => kind === "movie" ? setMovieTemplate(next) : setSeriesTemplate(next);
  const [title, setTitle] = useState("Example Movie");
  const [year, setYear] = useState("2026");
  const [season, setSeason] = useState("1");
  const [episode, setEpisode] = useState("2");
  const [episodeTitle, setEpisodeTitle] = useState("The Arrival");
  const [quality, setQuality] = useState("1080p WEB-DL");
  const [original, setOriginal] = useState("Example.Movie.2026.1080p.mkv");
  const [busy, setBusy] = useState(false);
  const [preview, setPreview] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  function changeKind(next: "movie" | "series") {
    setKind(next);
    // Retain each media type’s edited template when toggling the preview.
    setTitle(next === "movie" ? "Example Movie" : "Example Series");
    setOriginal(next === "movie" ? "Example.Movie.2026.1080p.mkv" : "Example.Series.S01E02.1080p.mkv");
    setPreview(null); setError(null);
  }

  async function run() {
    setBusy(true); setPreview(null); setError(null);
    try {
      const result = await api<{ fileName: string; applied: boolean }>("POST", "/api/naming/preview", {
        kind, template, title, originalFile: original,
        year: Number(year), season: Number(season), episode: Number(episode), episodeTitle, quality,
      });
      setPreview(result.fileName);
    } catch (e) { setError((e as Error).message); }
    finally { setBusy(false); }
  }

  async function saveNaming() {
    setSaveBusy(true); setSaveMessage(null);
    try {
      await api("PUT", "/api/settings", {
        renameOnImport: rename, movieNamingTemplate: movieTemplate, seriesNamingTemplate: seriesTemplate,
      });
      setSaveMessage("Naming preferences saved. Only explicitly approved manual imports can use renaming.");
      onSaved();
    } catch (e) { setSaveMessage((e as Error).message); }
    finally { setSaveBusy(false); }
  }

  return (
    <form className="card" onSubmit={e => { e.preventDefault(); void run(); }}>
      <h2>Import file naming</h2>
      <p className="muted">Preview the exact filename before saving a policy. Renaming applies only when you explicitly approve a completed download's import preview. It never renames a seeding torrent or existing library file. Automatic importing remains disabled.</p>
      <label>Media type
        <select aria-label="Naming media type" value={kind} onChange={e => changeKind(e.target.value as "movie" | "series")}>
          <option value="movie">Movie</option>
          <option value="series">TV episode</option>
        </select>
      </label>
      <label>Filename template<input aria-label="Filename template" value={template} onChange={e => setTemplate(e.target.value)} maxLength={220} required /></label>
      <p className="muted">Tokens: {"{Title}"}, {"{Year}"}, {"{Season:00}"}, {"{Episode:00}"}, {"{EpisodeTitle}"}, {"{Quality}"}, {"{ReleaseGroup}"}, {"{OriginalName}"}. Extension is retained automatically.</p>
      <div className="row">
        <label>Title<input value={title} onChange={e => setTitle(e.target.value)} required /></label>
        {kind === "movie" ? <label>Year<input type="number" min="1900" max="2100" value={year} onChange={e => setYear(e.target.value)} /></label> :
          <>
            <label>Season<input type="number" min="0" max="999" value={season} onChange={e => setSeason(e.target.value)} /></label>
            <label>Episode<input type="number" min="1" max="999" value={episode} onChange={e => setEpisode(e.target.value)} /></label>
            <label>Episode title<input value={episodeTitle} onChange={e => setEpisodeTitle(e.target.value)} /></label>
          </>}
        <label>Quality<input value={quality} onChange={e => setQuality(e.target.value)} /></label>
        <label>Original filename<input value={original} onChange={e => setOriginal(e.target.value)} required /></label>
      </div>
      <ErrorLine message={error} />
      {preview && <p aria-live="polite">Preview filename: <code>{preview}</code></p>}
      <button type="submit" disabled={busy}>{busy ? "Previewing…" : "Preview filename"}</button>
      <div className="row">
        <label className="inline"><input type="checkbox" checked={rename} onChange={e => setRename(e.target.checked)} /> Rename files in confirmed manual imports (off by default)</label>
        <button type="button" disabled={saveBusy} onClick={() => void saveNaming()}>{saveBusy ? "Saving…" : "Save naming preferences"}</button>
      </div>
      {saveMessage && <p role="status">{saveMessage}</p>}
    </form>
  );
}

function ProfilesSection() {
  const { data: profiles, reload: reloadProfiles } = useLoad<QualityProfile[]>("/api/quality-profiles");
  const { data: settings, reload: reloadSettings } = useLoad<SettingsData>("/api/settings");
  const [editing, setEditing] = useState<number | null>(null);
  const [confirmDelete, setConfirmDelete] = useState<number | null>(null);
  const [busy, setBusy] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);

  async function removeProfile(id: number) {
    setBusy(id); setError(null);
    try {
      await api("DELETE", `/api/quality-profiles/${id}`);
      setConfirmDelete(null);
      reloadProfiles();
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(null);
    }
  }

  return (
    <>
      <h2>Profiles</h2>
      <div className="card" id="profiles-list">
        <h2>Quality profiles</h2>
        <p className="muted">Edit quality limits without changing media files. Profiles in use or set as defaults cannot be deleted until they are reassigned.</p>
        <ErrorLine message={error} />
        <ul>{profiles?.map(p => (
          <li key={p.id}>
            <div className="row">
              <span>{p.name}: minimum {p.minResolution}p, cutoff {p.cutoffResolution}p {p.allowWebSources ? "" : "(no web sources)"}</span>
              <button type="button" aria-label={`Edit profile ${p.name}`} disabled={busy !== null}
                onClick={() => { setEditing(p.id); setConfirmDelete(null); setError(null); }}>Edit</button>
              <button type="button" aria-label={`Delete profile ${p.name}`} disabled={busy !== null}
                onClick={() => { setConfirmDelete(p.id); setEditing(null); setError(null); }}>Delete</button>
            </div>
            {confirmDelete === p.id && <div className="row">
              <span>Delete quality profile "{p.name}"? This cannot be undone.</span>
              <button type="button" disabled={busy !== null} onClick={() => void removeProfile(p.id)}>
                {busy === p.id ? "Deleting…" : "Confirm delete"}
              </button>
              <button type="button" onClick={() => setConfirmDelete(null)} disabled={busy !== null}>Cancel</button>
            </div>}
            {editing === p.id && <ProfileForm key={p.id} initial={p} onSaved={() => {
              setEditing(null); reloadProfiles();
            }} onCancel={() => setEditing(null)} />}
          </li>
        ))}</ul>
        <h3>Add quality profile</h3>
        <ProfileForm onSaved={reloadProfiles} />
      </div>
      {settings && profiles && (
        <div id="profiles-defaults"><DefaultProfilesForm data={settings} profiles={profiles} onSaved={reloadSettings} /></div>
      )}
    </>
  );
}

function DefaultProfilesForm({ data, profiles, onSaved }: { data: SettingsData; profiles: QualityProfile[]; onSaved: () => void }) {
  const [movieProfile, setMovieProfile] = useState<number>(data.defaultMovieProfileId ?? profiles[0]?.id ?? 0);
  const [seriesProfile, setSeriesProfile] = useState<number>(data.defaultSeriesProfileId ?? profiles[0]?.id ?? 0);
  const [message, setMessage] = useState<string | null>(null);
  return (
    <form className="card" onSubmit={(e) => { e.preventDefault(); void saveSettings({ defaultMovieProfileId: movieProfile, defaultSeriesProfileId: seriesProfile }, setMessage, onSaved); }}>
      <h2>Default profiles</h2>
      <p className="muted">The Add dialogs start from these profiles, separately per media type. Changing a default never rewrites a title already in OneArr.</p>
      <label>Default movie profile
        <select aria-label="Default movie profile" value={movieProfile} onChange={(e) => setMovieProfile(Number(e.target.value))}>
          {profiles.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
        </select>
      </label>
      <label>Default series profile
        <select aria-label="Default series profile" value={seriesProfile} onChange={(e) => setSeriesProfile(Number(e.target.value))}>
          {profiles.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
        </select>
      </label>
      <ErrorLine message={message} />
      <button className="primary" type="submit">Save default profiles</button>
    </form>
  );
}

function ProfileForm({ initial, onSaved, onCancel }: { initial?: QualityProfile; onSaved: () => void; onCancel?: () => void }) {
  const [name, setName] = useState(initial?.name ?? "");
  const [min, setMin] = useState(initial?.minResolution ?? 720);
  const [cutoff, setCutoff] = useState(initial?.cutoffResolution ?? 1080);
  const [web, setWeb] = useState(initial?.allowWebSources ?? true);
  const [sources, setSources] = useState(initial?.allowedSources ?? "");
  const [minSize, setMinSize] = useState(initial?.minSizeMb ?? 0);
  const [maxSize, setMaxSize] = useState(initial?.maxSizeMb ?? 0);
  const [must, setMust] = useState(initial?.mustContain ?? "");
  const [mustNot, setMustNot] = useState(initial?.mustNotContain ?? "");
  const [preferred, setPreferred] = useState(initial?.preferredWords ?? "");
  const [upgrades, setUpgrades] = useState(initial?.upgradesAllowed ?? false);
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState<string | null>(null);
  return (
    <form className="row" aria-label={initial ? `Edit ${initial.name}` : "Add quality profile"}
      onSubmit={async (e) => {
        e.preventDefault(); setErr(null);
        if (cutoff < min) { setErr("Cutoff cannot be lower than the minimum resolution."); return; }
        setBusy(true);
        try {
          await api(initial ? "PUT" : "POST",
            initial ? `/api/quality-profiles/${initial.id}` : "/api/quality-profiles",
            { name, minResolution: min, cutoffResolution: cutoff, allowWebSources: web,
              allowedSources: sources, minSizeMb: minSize, maxSizeMb: maxSize,
              mustContain: must, mustNotContain: mustNot, preferredWords: preferred, upgradesAllowed: upgrades });
          if (!initial) setName("");
          onSaved();
        } catch (x) { setErr((x as Error).message); }
        finally { setBusy(false); }
      }}>
      <input aria-label={initial ? "Edit profile name" : "Profile name"} placeholder="Name" value={name} maxLength={80}
        onChange={(e) => setName(e.target.value)} required />
      <select aria-label="Minimum resolution" value={min} onChange={(e) => setMin(Number(e.target.value))}>
        {[480, 720, 1080, 2160].map((r) => <option key={r} value={r}>min {r}p</option>)}
      </select>
      <select aria-label="Cutoff resolution" value={cutoff} onChange={(e) => setCutoff(Number(e.target.value))}>
        {[480, 720, 1080, 2160].map((r) => <option key={r} value={r}>cutoff {r}p</option>)}
      </select>
      <label className="inline"><input type="checkbox" checked={web} onChange={(e) => setWeb(e.target.checked)} /> allow web sources</label>
      <details>
        <summary>More rules</summary>
        <label>Allowed sources (comma separated: bluray, remux, webdl, webrip, hdtv; blank = all)
          <input aria-label="Allowed sources" value={sources} onChange={(e) => setSources(e.target.value)} placeholder="bluray, webdl" /></label>
        <label>Minimum size per movie or episode (MB, 0 = none)
          <input aria-label="Minimum size MB" type="number" min={0} value={minSize} onChange={(e) => setMinSize(Number(e.target.value))} /></label>
        <label>Maximum size per movie or episode (MB, 0 = none)
          <input aria-label="Maximum size MB" type="number" min={0} value={maxSize} onChange={(e) => setMaxSize(Number(e.target.value))} /></label>
        <label>Must contain one of (comma separated)
          <input aria-label="Must contain" value={must} onChange={(e) => setMust(e.target.value)} /></label>
        <label>Must not contain (comma separated)
          <input aria-label="Must not contain" value={mustNot} onChange={(e) => setMustNot(e.target.value)} placeholder="HDR, HEVC" /></label>
        <label>Preferred words, ranked higher (comma separated)
          <input aria-label="Preferred words" value={preferred} onChange={(e) => setPreferred(e.target.value)} placeholder="x265, NTb" /></label>
        <label className="inline"><input type="checkbox" checked={upgrades} onChange={(e) => setUpgrades(e.target.checked)} /> upgrade existing files (below the cutoff, and PROPER/REPACK fixes)</label>
        <p className="muted">Upgrades replace a file only after the better one has imported, moving the old file to the recycle bin set under Import paths. Without a recycle bin nothing is upgraded.</p>
      </details>
      <button type="submit" disabled={busy}>{busy ? "Saving…" : initial ? "Save profile" : "Add profile"}</button>
      {initial && <button type="button" disabled={busy} onClick={onCancel}>Cancel edit</button>}
      <ErrorLine message={err} />
    </form>
  );
}

function IndexersSection() {
  const { data: indexers, error, reload } = useLoad<Indexer[]>("/api/indexers");
  const [query, setQuery] = useState("");
  const [enabledFilter, setEnabledFilter] = useState("all");
  const [healthFilter, setHealthFilter] = useState("all");
  const [sort, setSort] = useState("priority");
  const [editing, setEditing] = useState<Indexer | "new" | null>(null);
  const [showCatalog, setShowCatalog] = useState(false);
  const [suggestedName, setSuggestedName] = useState("");
  const [suggestedUrl, setSuggestedUrl] = useState("");
  const [suggestedNativeId, setSuggestedNativeId] = useState("");
  const [suggestedProtocol, setSuggestedProtocol] = useState<"rss" | "torznab">("torznab");
  const [busy, setBusy] = useState<string | null>(null);
  const [testResult, setTestResult] = useState<string | null>(null);
  const [confirmDelete, setConfirmDelete] = useState<number | null>(null);
  const [message, setMessage] = useState<string | null>(null);

  const list = (indexers ?? []).filter((i) =>
    (query === "" || i.name.toLowerCase().includes(query.toLowerCase()) || i.host.toLowerCase().includes(query.toLowerCase())) &&
    (enabledFilter === "all" || (enabledFilter === "enabled" ? i.enabled : !i.enabled)) &&
    (healthFilter === "all" || i.healthStatus === healthFilter));
  list.sort((a, b) => sort === "name" ? a.name.localeCompare(b.name) : sort === "health" ? a.healthStatus.localeCompare(b.healthStatus) : (a.priority - b.priority) || (a.id - b.id));

  async function testRow(i: Indexer) {
    setBusy(`indexer-${i.id}`); setMessage(null);
    try {
      const res = await api<ConnectionTestResult>("POST", "/api/connections/test", { service: i.protocol === "TorrentLeech" ? "native-tracker" : "torznab", indexerId: i.id });
      setTestResult(res.detail);
      reload();
    } catch (x) { setMessage((x as Error).message); }
    finally { setBusy(null); }
  }

  async function testAll() {
    setBusy("all"); setMessage(null);
    try {
      const res = await api<{ results: { kind: string; name: string; ok: boolean; detail: string }[]; tested: number; passed: number }>("POST", "/api/connections/test-all");
      setTestResult(`Tested ${res.tested}, passed ${res.passed}. ` + res.results.map((r) => `${r.name}: ${r.ok ? "ok" : r.detail}`).join(" · "));
      reload();
    } catch (x) { setMessage((x as Error).message); }
    finally { setBusy(null); }
  }

  async function toggleEnabled(i: Indexer) {
    setBusy(`toggle-${i.id}`); setMessage(null);
    try {
      await api("PUT", `/api/indexers/${i.id}`, { name: i.name, baseUrl: i.baseUrl, apiKey: "", enabled: !i.enabled, moviesEnabled: i.moviesEnabled, tvEnabled: i.tvEnabled, priority: i.priority });
      reload();
    } catch (x) { setMessage((x as Error).message); }
    finally { setBusy(null); }
  }

  async function remove(i: Indexer) {
    setBusy(`delete-${i.id}`); setMessage(null);
    try { await api("DELETE", `/api/indexers/${i.id}`); setConfirmDelete(null); reload(); }
    catch (x) { setMessage((x as Error).message); }
    finally { setBusy(null); }
  }

  return (
    <>
      <h2>Indexers</h2>
      <div className="card" id="indexers-list">
        <div className="row spread">
          <h2>Indexers (Torznab / RSS)</h2>
          <div className="row">
            <button onClick={() => setShowCatalog(true)}>Browse tracker catalog</button>
            <button onClick={() => { setSuggestedName(""); setSuggestedUrl(""); setSuggestedNativeId(""); setSuggestedProtocol("rss"); setEditing("new"); }}>Add RSS feed</button>
            <button onClick={() => { setSuggestedName(""); setSuggestedUrl(""); setSuggestedNativeId(""); setSuggestedProtocol("torznab"); setEditing("new"); }}>Add indexer</button>
            <button disabled={busy !== null} onClick={testAll}>{busy === "all" ? "Testing…" : "Test all"}</button>
          </div>
        </div>
        <p className="muted">Keys are stored server-side and never shown again. Lower priority is searched first; equal priorities fall back to order added. Tests are read-only and update only that indexer's health.</p>
        <div className="row">
          <input aria-label="Filter indexers" placeholder="Filter by name or host" value={query} onChange={(e) => setQuery(e.target.value)} />
          <select aria-label="Enabled filter" value={enabledFilter} onChange={(e) => setEnabledFilter(e.target.value)}>
            <option value="all">All states</option><option value="enabled">Enabled</option><option value="disabled">Disabled</option>
          </select>
          <select aria-label="Health filter" value={healthFilter} onChange={(e) => setHealthFilter(e.target.value)}>
            <option value="all">All health</option><option value="Healthy">Healthy</option><option value="Failed">Failed</option><option value="Not tested">Not tested</option><option value="Disabled">Disabled</option>
          </select>
          <select aria-label="Sort indexers" value={sort} onChange={(e) => setSort(e.target.value)}>
            <option value="priority">Sort: priority</option><option value="name">Sort: name</option><option value="health">Sort: health</option>
          </select>
        </div>
        <ErrorLine message={error} />
        <ErrorLine message={message} />
        {testResult && <p className="muted">{testResult}</p>}
        {indexers === null && <p className="muted">Loading…</p>}
        {indexers !== null && list.length === 0 && <p className="muted">No indexers match. Add one to search it.</p>}
        <div className="manage-list">
          {list.map((i) => (
            <div key={i.id} className="manage-row">
              <div>
                <div className="manage-name">{i.name}</div>
                <div className="muted">{i.host} · {i.protocol} · priority {i.priority} · {i.moviesEnabled ? "movies" : "no movies"} · {i.tvEnabled ? "TV" : "no TV"}{i.rssSync ? " · RSS sync" : ""} · {i.protocol === "RSS" || i.protocol === "Nyaa RSS" ? "no API key" : `key ${i.hasKey ? "configured" : "not set"}`}</div>
              </div>
              <div>
                <span className={i.healthStatus === "Healthy" ? "badge ok" : i.healthStatus === "Failed" ? "badge bad" : "badge"}>{i.healthStatus}</span>
                <div className="muted">{i.lastTestedAt ? `tested ${new Date(i.lastTestedAt).toLocaleString()}` : "never tested"}</div>
                {i.lastError && <div className="error">{i.lastError}</div>}
              </div>
              <div className="manage-actions">
                <button className="small" disabled={busy !== null} onClick={() => testRow(i)}>{busy === `indexer-${i.id}` ? "Testing…" : "Test"}</button>
                <button className="small" onClick={() => setEditing(i)}>Edit</button>
                <button className="small" disabled={busy !== null} onClick={() => toggleEnabled(i)}>{i.enabled ? "Disable" : "Enable"}</button>
                {confirmDelete === i.id ? (
                  <>
                    <button className="small danger" disabled={busy !== null} onClick={() => remove(i)}>Confirm delete</button>
                    <button className="small" onClick={() => setConfirmDelete(null)}>Cancel</button>
                  </>
                ) : (
                  <button className="small danger" onClick={() => setConfirmDelete(i.id)}>Delete</button>
                )}
              </div>
            </div>
          ))}
        </div>
      </div>
      {showCatalog && <TrackerCatalog onClose={() => setShowCatalog(false)}
        onGeneric={(name, url) => { setSuggestedName(name); setSuggestedUrl(url ?? ""); setSuggestedNativeId(""); setSuggestedProtocol(url?.startsWith("https://nyaa.si/") ? "rss" : "torznab"); setShowCatalog(false); setEditing("new"); }}
        onNative={(name, url, trackerId) => { setSuggestedName(name); setSuggestedUrl(url); setSuggestedNativeId(trackerId); setSuggestedProtocol("torznab"); setShowCatalog(false); setEditing("new"); }} />}
      {editing && <IndexerDialog initial={editing === "new" ? null : editing} suggestedName={suggestedName} suggestedUrl={suggestedUrl} suggestedNativeId={suggestedNativeId} suggestedProtocol={suggestedProtocol} onClose={() => setEditing(null)} onSaved={() => { setEditing(null); reload(); }} />}
    </>
  );
}

function IndexerDialog({ initial, suggestedName, suggestedUrl, suggestedNativeId, suggestedProtocol, onClose, onSaved }: { initial: Indexer | null; suggestedName?: string; suggestedUrl?: string; suggestedNativeId?: string; suggestedProtocol?: "rss" | "torznab"; onClose: () => void; onSaved: () => void }) {
  const [name, setName] = useState(initial?.name ?? suggestedName ?? "");
  const [url, setUrl] = useState(initial?.baseUrl ?? suggestedUrl ?? "");
  const [key, setKey] = useState("");
  const nativeId = initial?.protocol === "TorrentLeech" ? "torrentleech" : suggestedNativeId ?? "";
  const [protocol, setProtocol] = useState<"rss" | "torznab">(
    initial?.protocol === "RSS" || initial?.protocol === "Nyaa RSS" ? "rss" : suggestedProtocol ?? "torznab");
  const [trackerUsername, setTrackerUsername] = useState("");
  const [trackerPassword, setTrackerPassword] = useState("");
  const [trackerAlt2fa, setTrackerAlt2fa] = useState("");
  const [enabled, setEnabled] = useState(initial?.enabled ?? true);
  const [movies, setMovies] = useState(initial?.moviesEnabled ?? (suggestedUrl?.startsWith("https://nyaa.si/") ? false : true));
  const [tv, setTv] = useState(initial?.tvEnabled ?? true);
  const [priority, setPriority] = useState(initial?.priority ?? 0);
  const [rssSync, setRssSync] = useState(initial?.rssSync ?? false);
  const [busy, setBusy] = useState(false);
  const [testing, setTesting] = useState(false);
  const [testResult, setTestResult] = useState<ConnectionTestResult | null>(null);
  const [err, setErr] = useState<string | null>(null);

  async function testUnsaved() {
    setTesting(true); setErr(null);
    try {
      // Editing: pass the saved record's id so the server reuses the stored key
      // when the field is blank, while still testing the form's unsaved URL.
      // Override tests never rewrite health and never return the secret.
      const body = nativeId ? {
        service: "native-tracker", ...(initial ? { indexerId: initial.id } : {}),
        trackerId: nativeId, baseUrl: url,
        trackerSettings: { username: trackerUsername, password: trackerPassword, alt2fatoken: trackerAlt2fa },
      } : initial
        ? { service: "torznab", indexerId: initial.id, baseUrl: url, apiKey: protocol === "rss" ? "" : key, protocol }
        : { service: "torznab", baseUrl: url, apiKey: protocol === "rss" ? "" : key, protocol };
      setTestResult(await api<ConnectionTestResult>("POST", "/api/connections/test", body));
    }
    catch (x) { setErr((x as Error).message); }
    finally { setTesting(false); }
  }

  async function save() {
    setErr(null); setBusy(true);
    try {
      const body = { name, baseUrl: url, apiKey: nativeId || protocol === "rss" ? "" : key,
        enabled, moviesEnabled: movies, tvEnabled: tv, priority, rssSync,
        protocol: nativeId ? undefined : protocol,
        ...(nativeId ? { trackerId: nativeId,
          trackerSettings: { username: trackerUsername, password: trackerPassword, alt2fatoken: trackerAlt2fa } } : {}) };
      if (initial) await api("PUT", `/api/indexers/${initial.id}`, body);
      else await api("POST", "/api/indexers", body);
      onSaved();
    } catch (x) { setErr((x as Error).message); }
    finally { setBusy(false); }
  }

  return (
    <div className="dialog-backdrop" role="presentation" onClick={(e) => { if (e.target === e.currentTarget) onClose(); }}>
      <div className="dialog card" role="dialog" aria-modal="true" aria-label={initial ? "Edit indexer" : "Add indexer"}>
        <h2>{initial ? "Edit indexer" : "Add indexer"}</h2>
        <form onSubmit={(e) => { e.preventDefault(); void save(); }}>
          <label>Name<input value={name} onChange={(e) => setName(e.target.value)} required /></label>
          {!nativeId && <label>Protocol<select aria-label="Indexer protocol" value={protocol} onChange={e => setProtocol(e.target.value as "rss" | "torznab")}>
            <option value="torznab">Torznab / Newznab (API)</option>
            <option value="rss">Public RSS / Atom feed (no API key)</option>
          </select></label>}
          <label>{protocol === "rss" && !nativeId ? "RSS feed URL" : "URL"}<input value={url} onChange={(e) => setUrl(e.target.value)}
            placeholder={protocol === "rss" && !nativeId ? "https://example.org/rss.xml" : "https://indexer.example/api"} required /></label>
          {nativeId === "torrentleech" ? <>
            <p className="muted">TorrentLeech native login. Fields are encrypted on the server and never returned to the browser.</p>
            <label>Username<input autoComplete="off" value={trackerUsername} onChange={e => setTrackerUsername(e.target.value)} placeholder={initial ? "Leave blank to preserve stored username" : "Account username"} required={!initial} /></label>
            <label>Password<input type="password" autoComplete="new-password" value={trackerPassword} onChange={e => setTrackerPassword(e.target.value)} placeholder={initial ? "Leave blank to preserve stored password" : "Account password"} required={!initial} /></label>
            <label>Alternate 2FA token (optional)<input type="password" autoComplete="off" value={trackerAlt2fa} onChange={e => setTrackerAlt2fa(e.target.value)} placeholder={initial ? "Leave blank to preserve stored value" : "From your tracker profile"} /></label>
          </> : protocol === "rss" ? <p className="muted">RSS has no API key. OneArr reads recent releases from the feed and filters locally; historical search is not supported. Entries must contain torrent/magnet links and sizes to be eligible for grabbing.</p>
          : <label>API key<input type="password" autoComplete="off" value={key} onChange={(e) => setKey(e.target.value)} placeholder={initial?.hasKey ? "Leave blank to keep the stored key" : "API key"} /></label>}
          <label className="inline"><input type="checkbox" checked={enabled} onChange={(e) => setEnabled(e.target.checked)} /> enabled</label>
          <label className="inline"><input type="checkbox" checked={movies} onChange={(e) => setMovies(e.target.checked)} /> movies</label>
          <label className="inline"><input type="checkbox" checked={tv} onChange={(e) => setTv(e.target.checked)} /> TV</label>
          <label>Priority<input type="number" value={priority} onChange={(e) => setPriority(Number(e.target.value))} /></label>
          <label className="inline"><input type="checkbox" checked={rssSync} onChange={(e) => setRssSync(e.target.checked)} /> RSS sync</label>
          <p className="muted">Every 15 minutes, read this indexer's newest releases and grab any that match a wanted episode or movie. Uses one request per sync. Needs automatic grabbing on.</p>
          <p className="muted">{nativeId ? "Test performs an actual website sign-in. Download links are retrieved with the authenticated session and sent to qBittorrent as torrent bytes." :
            initial ? "Lower priority is searched first. Testing checks these values without saving; a blank key tests the stored key." : "Lower priority is searched first. Testing checks these exact values without saving."}</p>
          <ErrorLine message={err} />
          {testResult && <p className={testResult.ok ? "ok" : "error"}>{testResult.detail}</p>}
          {testResult?.categories && testResult.categories.length > 0 && <p className="muted">Categories: {testResult.categories.slice(0, 20).map((c) => `${c.id} ${c.name}`).join(", ")} · search: {testResult.searchAvailable ? "yes" : "no"}, TV search: {testResult.tvSearchAvailable ? "yes" : "no"}, movie search: {testResult.movieSearchAvailable ? "yes" : "no"}</p>}
          <div className="row">
            <button type="button" disabled={testing || !url} onClick={testUnsaved}>{testing ? "Testing…" : "Test"}</button>
            <button className="primary" type="submit" disabled={busy}>{busy ? "Saving…" : "Save"}</button>
            <button type="button" onClick={onClose}>Cancel</button>
          </div>
        </form>
      </div>
    </div>
  );
}

function ClientsSection() {
  const { data: clients, error, reload } = useLoad<DownloadClient[]>("/api/download-clients");
  const [query, setQuery] = useState("");
  const [enabledFilter, setEnabledFilter] = useState("all");
  const [healthFilter, setHealthFilter] = useState("all");
  const [sort, setSort] = useState("name");
  const [editing, setEditing] = useState<DownloadClient | "new" | null>(null);
  const [pathClient, setPathClient] = useState<DownloadClient | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [testResult, setTestResult] = useState<string | null>(null);
  const [confirmDelete, setConfirmDelete] = useState<number | null>(null);
  const [message, setMessage] = useState<string | null>(null);

  const list = (clients ?? []).filter((c) =>
    (query === "" || c.name.toLowerCase().includes(query.toLowerCase()) || c.host.toLowerCase().includes(query.toLowerCase())) &&
    (enabledFilter === "all" || (enabledFilter === "enabled" ? c.enabled : !c.enabled)) &&
    (healthFilter === "all" || c.healthStatus === healthFilter));
  list.sort((a, b) => sort === "health" ? a.healthStatus.localeCompare(b.healthStatus) : a.name.localeCompare(b.name));

  async function testRow(c: DownloadClient) {
    setBusy(`client-${c.id}`); setMessage(null);
    try {
      const res = await api<ConnectionTestResult>("POST", "/api/connections/test", { service: "qbittorrent", clientId: c.id });
      setTestResult(res.detail);
      reload();
    } catch (x) { setMessage((x as Error).message); }
    finally { setBusy(null); }
  }

  async function testAll() {
    setBusy("all"); setMessage(null);
    try {
      const res = await api<{ results: { kind: string; name: string; ok: boolean; detail: string }[]; tested: number; passed: number }>("POST", "/api/connections/test-all");
      setTestResult(`Tested ${res.tested}, passed ${res.passed}. ` + res.results.map((r) => `${r.name}: ${r.ok ? "ok" : r.detail}`).join(" · "));
      reload();
    } catch (x) { setMessage((x as Error).message); }
    finally { setBusy(null); }
  }

  async function toggleEnabled(c: DownloadClient) {
    setBusy(`toggle-${c.id}`); setMessage(null);
    try {
      await api("PUT", `/api/download-clients/${c.id}`, { name: c.name, baseUrl: c.baseUrl, username: c.username, password: "", movieCategory: c.movieCategory, tvCategory: c.tvCategory, enabled: !c.enabled });
      reload();
    } catch (x) { setMessage((x as Error).message); }
    finally { setBusy(null); }
  }

  async function remove(c: DownloadClient) {
    setBusy(`delete-${c.id}`); setMessage(null);
    try { await api("DELETE", `/api/download-clients/${c.id}`); setConfirmDelete(null); reload(); }
    catch (x) { setMessage((x as Error).message); }
    finally { setBusy(null); }
  }

  return (
    <>
      <h2>Download Clients</h2>
      <div className="card" id="clients-list">
        <div className="row spread">
          <h2>Download clients (qBittorrent)</h2>
          <div className="row">
            <button onClick={() => setEditing("new")}>Add client</button>
            <button disabled={busy !== null} onClick={testAll}>{busy === "all" ? "Testing…" : "Test all"}</button>
          </div>
        </div>
        <p className="muted">Credentials are stored server-side and never returned to the browser. Disabling or deleting a client never reassigns its downloads or marks them missing. Tests only sign in and list categories — they never add, pause, or delete torrents.</p>
        <div className="row">
          <input aria-label="Filter clients" placeholder="Filter by name or host" value={query} onChange={(e) => setQuery(e.target.value)} />
          <select aria-label="Enabled filter" value={enabledFilter} onChange={(e) => setEnabledFilter(e.target.value)}>
            <option value="all">All states</option><option value="enabled">Enabled</option><option value="disabled">Disabled</option>
          </select>
          <select aria-label="Health filter" value={healthFilter} onChange={(e) => setHealthFilter(e.target.value)}>
            <option value="all">All health</option><option value="Connected">Connected</option><option value="Failed">Failed</option><option value="Not tested">Not tested</option><option value="Disabled">Disabled</option>
          </select>
          <select aria-label="Sort clients" value={sort} onChange={(e) => setSort(e.target.value)}>
            <option value="name">Sort: name</option><option value="health">Sort: health</option>
          </select>
        </div>
        <ErrorLine message={error} />
        <ErrorLine message={message} />
        {testResult && <p className="muted">{testResult}</p>}
        {clients === null && <p className="muted">Loading…</p>}
        {clients !== null && list.length === 0 && <p className="muted">No download clients match. Add one to grab releases.</p>}
        <div className="manage-list">
          {list.map((c) => (
            <div key={c.id} className="manage-row">
              <div>
                <div className="manage-name">{c.name}</div>
                <div className="muted">{c.host} · {c.type} · {c.movieCategory} / {c.tvCategory} · password {c.hasPassword ? "configured" : "not set"}</div>
              </div>
              <div>
                <span className={c.healthStatus === "Connected" ? "badge ok" : c.healthStatus === "Failed" ? "badge bad" : "badge"}>{c.healthStatus}</span>
                <div className="muted">{c.lastSeenAt ? `last contact ${new Date(c.lastSeenAt).toLocaleString()}` : c.lastCheckedAt ? `checked ${new Date(c.lastCheckedAt).toLocaleString()}` : "never tested"}</div>
                {c.lastError && <div className="error">{c.lastError}</div>}
              </div>
              <div className="manage-actions">
                <button className="small" disabled={busy !== null} onClick={() => testRow(c)}>{busy === `client-${c.id}` ? "Testing…" : "Test"}</button>
                <button className="small" onClick={() => setEditing(c)}>Edit</button>
                <button className="small" onClick={() => setPathClient(c)}>Paths</button>
                <button className="small" disabled={busy !== null} onClick={() => toggleEnabled(c)}>{c.enabled ? "Disable" : "Enable"}</button>
                {confirmDelete === c.id ? (
                  <>
                    <button className="small danger" disabled={busy !== null} onClick={() => remove(c)}>Confirm delete</button>
                    <button className="small" onClick={() => setConfirmDelete(null)}>Cancel</button>
                  </>
                ) : (
                  <button className="small danger" onClick={() => setConfirmDelete(c.id)}>Delete</button>
                )}
              </div>
            </div>
          ))}
        </div>
      </div>
      {editing && <ClientDialog initial={editing === "new" ? null : editing} onClose={() => setEditing(null)} onSaved={() => { setEditing(null); reload(); }} />}
      {pathClient && <ClientPathMappingDialog client={pathClient} onClose={() => setPathClient(null)} />}
    </>
  );
}

function ClientPathMappingDialog({ client, onClose }: { client: DownloadClient; onClose: () => void }) {
  const { data, error, reload } = useLoad<{ mapping: { remotePrefix: string; localPrefix: string } | null }>(
    `/api/download-clients/${client.id}/path-mapping`);
  const [remote, setRemote] = useState("");
  const [local, setLocal] = useState("");
  const [reported, setReported] = useState("/downloads/Show/episode.mkv");
  const [preview, setPreview] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (data?.mapping) {
      setRemote(data.mapping.remotePrefix);
      setLocal(data.mapping.localPrefix);
    }
  }, [data]);

  async function test() {
    setBusy(true); setMessage(null); setPreview(null);
    try {
      const result = await api<{ localPath: string; exists: boolean }>("POST",
        `/api/download-clients/${client.id}/path-mapping/preview`,
        { remotePrefix: remote, localPrefix: local, reportedPath: reported });
      setPreview(`${result.localPath} (${result.exists ? "exists" : "not found"})`);
    } catch (e) { setMessage((e as Error).message); }
    finally { setBusy(false); }
  }

  async function save() {
    setBusy(true); setMessage(null);
    try {
      await api("PUT", `/api/download-clients/${client.id}/path-mapping`,
        { remotePrefix: remote, localPrefix: local });
      setMessage("Saved. Import previews now translate this client's reported paths.");
      reload();
    } catch (e) { setMessage((e as Error).message); }
    finally { setBusy(false); }
  }

  async function remove() {
    setBusy(true); setMessage(null);
    try {
      await api("DELETE", `/api/download-clients/${client.id}/path-mapping`);
      setRemote(""); setLocal(""); setPreview(null);
      setMessage("Download path mapping cleared.");
      reload();
    } catch (e) { setMessage((e as Error).message); }
    finally { setBusy(false); }
  }

  return (
    <div className="dialog-backdrop" role="presentation" onClick={e => { if (e.target === e.currentTarget) onClose(); }}>
      <div className="dialog card" role="dialog" aria-modal="true" aria-label="Download client path mapping">
        <h2>Remote download paths — {client.name}</h2>
        <p className="muted">Use only when qBittorrent reports a remote Linux path but OneArr sees the files at another local folder. This is different from Sonarr/Radarr library migration mappings. One mapping per client; the mapped folder must exist within the configured torrent root. Import checks the mapping again before writing.</p>
        <ErrorLine message={error} />
        <label>Remote path prefix<input aria-label="Remote download prefix" value={remote} placeholder="/downloads" onChange={e => setRemote(e.target.value)} /></label>
        <label>Local mounted folder<input aria-label="Mapped local folder" value={local} placeholder="D:\\Downloads" onChange={e => setLocal(e.target.value)} /></label>
        <label>Example qBittorrent content path<input aria-label="Example reported path" value={reported} onChange={e => setReported(e.target.value)} /></label>
        <ErrorLine message={message} />
        {preview && <p aria-live="polite">Mapped path: <code>{preview}</code></p>}
        <div className="row">
          <button type="button" disabled={busy || !remote || !local || !reported} onClick={() => void test()}>Preview path</button>
          <button className="primary" type="button" disabled={busy || !remote || !local} onClick={() => void save()}>Save mapping</button>
          {data?.mapping && <button type="button" disabled={busy} onClick={() => void remove()}>Remove mapping</button>}
          <button type="button" onClick={onClose}>Close</button>
        </div>
      </div>
    </div>
  );
}

function ClientDialog({ initial, onClose, onSaved }: { initial: DownloadClient | null; onClose: () => void; onSaved: () => void }) {
  const [name, setName] = useState(initial?.name ?? "qBittorrent");
  const [url, setUrl] = useState(initial?.baseUrl ?? "");
  const [user, setUser] = useState(initial?.username ?? "");
  const [pass, setPass] = useState("");
  const [movie, setMovie] = useState(initial?.movieCategory ?? "onearr-movies");
  const [tv, setTv] = useState(initial?.tvCategory ?? "onearr-tv");
  const [enabled, setEnabled] = useState(initial?.enabled ?? true);
  const [busy, setBusy] = useState(false);
  const [testing, setTesting] = useState(false);
  const [testResult, setTestResult] = useState<ConnectionTestResult | null>(null);
  const [err, setErr] = useState<string | null>(null);

  async function testUnsaved() {
    setTesting(true); setErr(null);
    try {
      // Editing: pass the saved record's id so the server reuses the stored
      // password when the field is blank, while still testing the form's
      // unsaved values. Override tests never rewrite health.
      const body = initial
        ? { service: "qbittorrent", clientId: initial.id, baseUrl: url, username: user, password: pass, movieCategory: movie, tvCategory: tv }
        : { service: "qbittorrent", baseUrl: url, username: user, password: pass, movieCategory: movie, tvCategory: tv };
      setTestResult(await api<ConnectionTestResult>("POST", "/api/connections/test", body));
    }
    catch (x) { setErr((x as Error).message); }
    finally { setTesting(false); }
  }

  async function save() {
    setErr(null); setBusy(true);
    try {
      const body = { name, baseUrl: url, username: user, password: pass, movieCategory: movie, tvCategory: tv, enabled };
      if (initial) await api("PUT", `/api/download-clients/${initial.id}`, body);
      else await api("POST", "/api/download-clients", body);
      onSaved();
    } catch (x) { setErr((x as Error).message); }
    finally { setBusy(false); }
  }

  return (
    <div className="dialog-backdrop" role="presentation" onClick={(e) => { if (e.target === e.currentTarget) onClose(); }}>
      <div className="dialog card" role="dialog" aria-modal="true" aria-label={initial ? "Edit download client" : "Add download client"}>
        <h2>{initial ? "Edit download client" : "Add download client"}</h2>
        <form onSubmit={(e) => { e.preventDefault(); void save(); }}>
          <label>Name<input value={name} onChange={(e) => setName(e.target.value)} required /></label>
          <label>URL<input value={url} onChange={(e) => setUrl(e.target.value)} placeholder="http://qbittorrent:8080" required /></label>
          <label>Username<input value={user} onChange={(e) => setUser(e.target.value)} /></label>
          <label>Password<input type="password" autoComplete="off" value={pass} onChange={(e) => setPass(e.target.value)} placeholder={initial?.hasPassword ? "Leave blank to keep the stored password" : "Password"} /></label>
          <label>Movie category<input value={movie} onChange={(e) => setMovie(e.target.value)} /></label>
          <label>TV category<input value={tv} onChange={(e) => setTv(e.target.value)} /></label>
          <label className="inline"><input type="checkbox" checked={enabled} onChange={(e) => setEnabled(e.target.checked)} /> enabled</label>
          <p className="muted">{initial ? "Testing signs in and lists these categories without saving, and never modifies torrents; a blank password tests the stored password." : "Testing signs in and lists these categories without saving, and never modifies torrents."}</p>
          <ErrorLine message={err} />
          {testResult && <p className={testResult.ok ? "ok" : "error"}>{testResult.detail}</p>}
          {testResult?.states && <p className="muted">Torrent states: {testResult.states.map((s) => `${s.state}: ${s.count}`).join(", ")} · content paths reported: {testResult.anyContentPath ? "yes" : "no"}</p>}
          <div className="row">
            <button type="button" disabled={testing || !url} onClick={testUnsaved}>{testing ? "Testing…" : "Test"}</button>
            <button className="primary" type="submit" disabled={busy}>{busy ? "Saving…" : "Save"}</button>
            <button type="button" onClick={onClose}>Cancel</button>
          </div>
        </form>
      </div>
    </div>
  );
}

function MetadataSection({ advanced }: { advanced: boolean }) {
  const { data, error, reload } = useLoad<SettingsData>("/api/settings");
  return (
    <>
      <h2>Metadata</h2>
      <ErrorLine message={error} />
      {data && (
        <div id="metadata-tmdb"><MetadataForm data={data} onSaved={reload} /></div>
      )}
      <div id="metadata-tests">{advanced ? <ConnectionTests scope="metadata" indexers={[]} clients={[]} /> : <p className="muted">Connection tests are an advanced item. Use Show Advanced in the sidebar to reveal them.</p>}</div>
    </>
  );
}

function MetadataForm({ data, onSaved }: { data: SettingsData; onSaved: () => void }) {
  const [tmdb, setTmdb] = useState("");
  const [message, setMessage] = useState<string | null>(null);
  return (
    <form className="card" onSubmit={(e) => { e.preventDefault(); void saveSettings({ tmdbApiKey: tmdb || undefined }, setMessage, onSaved); setTmdb(""); }}>
      <h2>TMDb</h2>
      <p className="muted">Search and adding titles need a free TMDb API key. The key is stored server-side and never shown back.</p>
      <label>TMDb API key {data.tmdbConfigured ? <span className="ok">configured</span> : <span className="error">not set</span>}
        <input type="password" autoComplete="off" value={tmdb} onChange={(e) => setTmdb(e.target.value)} placeholder={data.tmdbConfigured ? "Leave blank to keep the stored key" : "Paste your TMDb v3 key or v4 read token"} />
      </label>
      <ErrorLine message={message} />
      <button className="primary" type="submit">Save TMDb key</button>
    </form>
  );
}

function NotificationsForm({ data, onSaved }: { data: SettingsData; onSaved: () => void }) {
  const [webhook, setWebhook] = useState("");
  const [grab, setGrab] = useState(data.notifyOnGrab ?? true);
  const [imported, setImported] = useState(data.notifyOnImport ?? true);
  const [failure, setFailure] = useState(data.notifyOnFailure ?? true);
  const [message, setMessage] = useState<string | null>(null);
  async function test() {
    setMessage(null);
    try { setMessage((await api<{ message: string }>("POST", "/api/notifications/test")).message); }
    catch (e) { setMessage((e as Error).message); }
  }
  return (
    <form className="card" onSubmit={(e) => {
      e.preventDefault();
      void saveSettings({ ...(webhook.trim() ? { notifyWebhook: webhook.trim() } : {}), notifyOnGrab: grab, notifyOnImport: imported, notifyOnFailure: failure }, setMessage, () => { setWebhook(""); onSaved(); });
    }}>
      <h2>Notifications</h2>
      <p className="muted">Send a message when a release is grabbed, imported, or fails. Paste a Discord channel webhook, or any URL that accepts a JSON POST.</p>
      <p className="muted">{data.notifyWebhookHost ? <>Webhook set ({data.notifyWebhookHost}). Leave the field blank to keep it.</> : "No webhook set."}</p>
      <label>Webhook URL
        <input aria-label="Webhook URL" type="password" autoComplete="off" value={webhook} onChange={(e) => setWebhook(e.target.value)} placeholder="https://discord.com/api/webhooks/…" />
      </label>
      <label className="inline"><input type="checkbox" checked={grab} onChange={(e) => setGrab(e.target.checked)} /> grabbed</label>
      <label className="inline"><input type="checkbox" checked={imported} onChange={(e) => setImported(e.target.checked)} /> imported</label>
      <label className="inline"><input type="checkbox" checked={failure} onChange={(e) => setFailure(e.target.checked)} /> failed or missing</label>
      <ErrorLine message={message} />
      <div className="row">
        <button className="primary" type="submit">Save notifications</button>
        <button type="button" disabled={!data.notifyWebhookHost} onClick={test}>Send test</button>
        {data.notifyWebhookHost && <button type="button" onClick={() => { if (confirm("Remove the webhook? Notifications stop.")) void saveSettings({ notifyWebhook: "" }, setMessage, onSaved); }}>Remove webhook</button>}
      </div>
    </form>
  );
}

function AutomationSection() {
  const { data, error, reload } = useLoad<SettingsData>("/api/settings");
  return (
    <>
      <h2>Automation</h2>
      <ErrorLine message={error} />
      <div id="automation-status"><AutomationStatus /></div>
      {data && (
        <>
          <div id="automation-toggle"><AutomationForm data={data} onSaved={reload} /></div>
          <div id="automation-import"><AutomaticImportForm data={data} onSaved={reload} /></div>
          <div id="automation-notify"><NotificationsForm data={data} onSaved={reload} /></div>
        </>
      )}
    </>
  );
}

function AutomationStatus() {
  const { data: settings } = useLoad<SettingsData>("/api/settings");
  const { data: status } = useLoad<any>("/api/library/status");
  if (!settings || !status) return null;
  const on = settings.automaticGrabbing === true;
  const gateOk = status.automation?.allowed === true;
  return (
    <div className="card">
      <h2>Automation</h2>
      <p className={on && gateOk ? "ok" : "error"}>
        Automatic grabbing is {on ? "ON" : "OFF"}. {gateOk ? "Library reconciled." : `Blocked: ${status.automation?.reason ?? "library not reconciled"}`}
      </p>
      <p className="muted">
        {on && !gateOk
          ? "The toggle is on, but automatic searches are still paused until the library check passes. That is the safety gate, not a bug: apply a complete library scan in the Library section below, and make sure every folder is reachable and every unmatched file is reviewed."
          : !on
            ? "Automatic grabbing stays off until you turn it on here. Even then, the library gate above must pass before any automatic search runs."
            : "Automatic searches may run for monitored wanted items with no file and no active or missing download."}
      </p>
    </div>
  );
}

function AutomationForm({ data, onSaved }: { data: SettingsData; onSaved: () => void }) {
  const [auto, setAuto] = useState<boolean>(data.automaticGrabbing ?? false);
  const [message, setMessage] = useState<string | null>(null);
  return (
    <form className="card" onSubmit={(e) => { e.preventDefault(); void saveSettings({ automaticGrabbing: auto }, setMessage, onSaved); }}>
      <h2>Automatic grabbing</h2>
      <label className="inline"><input type="checkbox" checked={auto} onChange={(e) => setAuto(e.target.checked)} /> Automatic grabbing (off by default)</label>
      <p className="muted">Turning this on does not bypass the library check: automatic searches only run when the library is reconciled, every folder is reachable, and no download is already active for an item. Until then, all grabs are manual. Keep it off during testing unless you have applied a complete library scan.</p>
      <ErrorLine message={message} />
      <button className="primary" type="submit">Save automation</button>
    </form>
  );
}

function AutomaticImportForm({ data, onSaved }: { data: SettingsData; onSaved: () => void }) {
  const [enabled, setEnabled] = useState<boolean>(data.automaticImport ?? false);
  const [message, setMessage] = useState<string | null>(null);
  const dryRun = data.dryRunImport;
  return (
    <form className="card" onSubmit={(e) => { e.preventDefault(); void saveSettings({ automaticImport: enabled }, setMessage, onSaved); }}>
      <h2>Completed-download importing</h2>
      <label className="inline"><input aria-label="Automatic completed-download importing" type="checkbox"
        checked={enabled} onChange={(e) => setEnabled(e.target.checked)} />
        Automatically import confidently matched completed downloads (off by default)
      </label>
      <p className="muted">Separate from automatic grabbing. Every five minutes, OneArr reviews completed qBittorrent jobs.
        Only recently verified downloads with unambiguous movie or episode matches can be imported.
        Files are hardlinked where possible or copied and verified; the torrent source is never moved or deleted.
        Conflicts, existing movies, multi-episode files, uncertain matches and incomplete torrents still require manual review.</p>
      <p className={dryRun ? "error" : "muted"}>
        {dryRun
          ? "Dry-run is currently ON under Media Management → Import paths. This blocks automatic physical imports even when this checkbox is enabled."
          : "Dry-run is OFF. If you enable automatic imports, the scheduler may begin creating files in your library. You can turn this off at any time."}
      </p>
      <p className="muted">Media Management → Naming controls whether imported files are renamed. Existing media files are never overwritten by automatic imports.</p>
      <ErrorLine message={message} />
      <button type="submit" className="primary">Save completed-download handling</button>
    </form>
  );
}

function GeneralSection() {
  const { data: auth } = useLoad<{ configured: boolean; authenticated: boolean }>("/api/auth/status");
  return (
    <>
      <h2>General</h2>
      <div className="card" id="general-app">
        <h2>Application</h2>
        <p className="muted">OneArr is a single-process application with a local SQLite database. There are no other server-wide settings to change here; application behaviour lives in Media Management, Automation, and the other categories.</p>
      </div>
      <div className="card" id="general-security">
        <h2>Security</h2>
        {auth && (
          <p className={auth.configured ? "ok" : "error"}>
            Administrator password: {auth.configured ? "set" : "not set"}. {auth.authenticated ? "You are signed in." : "You are not signed in."}
          </p>
        )}
        <p className="muted">The administrator password is stored as a salted PBKDF2 hash. API keys and download-client passwords are stored server-side and are never returned to the browser. There is no password-change screen yet; changing the administrator password is not currently supported from this UI.</p>
      </div>
    </>
  );
}

function UiSection({ advanced, onAdvanced }: { advanced: boolean; onAdvanced: (v: boolean) => void }) {
  const [view, setView] = useState<"grid" | "list">(() => {
    try { return (localStorage.getItem("onearr.view") as "grid" | "list") || "grid"; } catch { return "grid"; }
  });
  function setViewMode(v: "grid" | "list") {
    setView(v);
    try { localStorage.setItem("onearr.view", v); } catch { /* best-effort */ }
  }
  return (
    <>
      <h2>UI</h2>
      <div className="card" id="ui-view">
        <h2>Default view</h2>
        <p className="muted">The Movies and Series pages remember this choice in your browser. Posters is the default.</p>
        <div className="row">
          <label className="inline"><input type="radio" name="ui-view" checked={view === "grid"} onChange={() => setViewMode("grid")} /> Posters</label>
          <label className="inline"><input type="radio" name="ui-view" checked={view === "list"} onChange={() => setViewMode("list")} /> List</label>
        </div>
      </div>
      <div className="card" id="ui-theme">
        <h2>Theme</h2>
        <p className="muted">OneArr follows your system theme: dark when your system is dark, light otherwise. There is no separate light/dark setting.</p>
      </div>
      <div className="card">
        <h2>Advanced settings</h2>
        <p className="muted">Advanced items are path mappings and connection tests. They are currently {advanced ? "shown" : "hidden"}.</p>
        <button onClick={() => onAdvanced(!advanced)}>{advanced ? "Hide Advanced" : "Show Advanced"}</button>
      </div>
    </>
  );
}

function ConnectionTests({ scope, indexers, clients }: { scope: "all" | "metadata" | "indexers" | "clients"; indexers: any[]; clients: any[] }) {
  const [result, setResult] = useState<ConnectionTestResult | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);

  async function test(label: string, body: Record<string, unknown>) {
    setBusy(label); setMessage(null);
    try {
      setResult(await api<ConnectionTestResult>("POST", "/api/connections/test", body));
    } catch (e) {
      setMessage((e as Error).message);
    } finally {
      setBusy(null);
    }
  }

  return (
    <div className="card">
      <h2>Connection tests</h2>
      <p className="muted">Read-only checks. Nothing is downloaded, imported, or written to another application, and no key or password is shown back.</p>
      <div className="row">
        {(scope === "all" || scope === "metadata") && <button disabled={busy !== null} onClick={() => test("tmdb", { service: "tmdb" })}>{busy === "tmdb" ? "Testing…" : "Test TMDb"}</button>}
        {(scope === "all" || scope === "indexers") && indexers.map((i: any) => (
          <button key={i.id} disabled={busy !== null} onClick={() => test(`indexer-${i.id}`, { service: i.protocol === "TorrentLeech" ? "native-tracker" : "torznab", indexerId: i.id })}>Test indexer: {i.name}</button>
        ))}
        {(scope === "all" || scope === "clients") && clients.map((c: any) => (
          <button key={c.id} disabled={busy !== null} onClick={() => test(`client-${c.id}`, { service: "qbittorrent", clientId: c.id })}>Test qBittorrent: {c.name}</button>
        ))}
      </div>
      <ErrorLine message={message} />
      {result && (
        <div>
          <p className={result.ok ? "ok" : "error"}>{result.detail}</p>
          {result.categories && result.categories.length > 0 && (
            <p className="muted">Categories: {result.categories.slice(0, 20).map((c) => `${c.id} ${c.name}`).join(", ")}
              {result.categories.length > 20 ? ` (+${result.categories.length - 20} more)` : ""} · search: {result.searchAvailable ? "yes" : "no"}, TV search: {result.tvSearchAvailable ? "yes" : "no"}, movie search: {result.movieSearchAvailable ? "yes" : "no"}</p>
          )}
          {result.states && <p className="muted">Torrent states: {result.states.map((s) => `${s.state}: ${s.count}`).join(", ")} · content paths reported: {result.anyContentPath ? "yes" : "no"}</p>}
        </div>
      )}
    </div>
  );
}
