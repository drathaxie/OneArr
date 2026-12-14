// Thin client for the OneArr API. The bearer token lives in sessionStorage (cleared when the tab closes).
// No service credentials are ever handled here: qBittorrent, indexer and TMDb keys stay on the server.

const TOKEN_KEY = "onearr.token";

export function getToken(): string | null {
  try {
    return sessionStorage.getItem(TOKEN_KEY);
  } catch {
    return null;
  }
}

export function setToken(token: string | null): void {
  try {
    if (token) sessionStorage.setItem(TOKEN_KEY, token);
    else sessionStorage.removeItem(TOKEN_KEY);
  } catch {
    /* storage unavailable: user must sign in again on reload */
  }
}

export class ApiError extends Error {
  constructor(public status: number, message: string, public data?: unknown) {
    super(message);
  }
}

export async function api<T = unknown>(method: string, path: string, body?: unknown): Promise<T> {
  const headers: Record<string, string> = { Accept: "application/json" };
  if (body !== undefined) headers["Content-Type"] = "application/json";
  const token = getToken();
  if (token) headers.Authorization = `Bearer ${token}`;

  const res = await fetch(path, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (res.status === 204) return undefined as T;
  const text = await res.text();
  const data = text ? JSON.parse(text) : undefined;
  if (!res.ok) {
    if (res.status === 401) setToken(null);
    throw new ApiError(res.status, data?.error ?? `Request failed (${res.status})`, data);
  }
  return data as T;
}

export type MediaKind = "movie" | "series";

export interface MediaItem {
  id: number;
  mediaType: "Movie" | "Series";
  providerId: string;
  title: string;
  year: number | null;
  overview: string | null;
  posterPath: string | null;
  monitored: boolean;
  qualityProfileId: number;
  rootFolder: string;
  hasFile: boolean;
  legacyPath?: string | null;
  legacySource?: string | null;
  /** Series: Complete/Partial/Missing/Unknown over monitored, aired episodes. Movies: Available/Missing. */
  availability?: string | null;
  /** Series only: monitored, aired episodes with a file / monitored, aired episodes in total. */
  availableEpisodes?: number | null;
  applicableEpisodes?: number | null;
}

export interface SettingsData {
  tmdbConfigured: boolean;
  dryRunImport: boolean;
  renameOnImport?: boolean;
  movieNamingTemplate?: string;
  seriesNamingTemplate?: string;
  torrentRoot: string | null;
  mediaRoot: string | null;
  recycleBin?: string | null;
  notifyWebhookHost?: string | null;
  notifyOnGrab?: boolean;
  notifyOnImport?: boolean;
  notifyOnFailure?: boolean;
  automaticGrabbing: boolean;
  automaticImport?: boolean;
  defaultMovieRoot: string | null;
  defaultSeriesRoot: string | null;
  defaultMovieProfileId: number | null;
  defaultSeriesProfileId: number | null;
}

export function posterUrl(posterPath: string | null | undefined): string | null {
  if (!posterPath) return null;
  if (posterPath.startsWith("http")) return posterPath;
  return `https://image.tmdb.org/t/p/w342${posterPath}`;
}

export interface DetailSeason {
  seasonNumber: number;
  monitored: boolean;
  episodeCount: number;
  hasFileCount: number;
  wantedCount: number;
}

export interface DetailEpisode {
  id: number;
  seasonNumber: number;
  episodeNumber: number;
  title: string;
  airDate: string | null;
  monitored: boolean;
  hasFile: boolean;
  resolution: number | null;
}

export interface MediaDetail {
  id: number;
  providerId?: string;
  mediaType: "Movie" | "Series";
  title: string;
  year: number | null;
  overview: string | null;
  posterPath: string | null;
  monitored: boolean;
  qualityProfileId: number;
  rootFolder: string;
  hasFile: boolean;
  legacyPath: string | null;
  legacySource: string | null;
  availability?: string | null;
  theatricalReleaseDate?: string | null;
  digitalReleaseDate?: string | null;
  physicalReleaseDate?: string | null;
  /** False for a movie still only in cinemas: automatic search waits for its digital or disc release. */
  releasedForSearch?: boolean;
  isAnime?: boolean;
  alternateTitles?: string[];
  availableEpisodes?: number | null;
  applicableEpisodes?: number | null;
  seasons: DetailSeason[];
  episodes: DetailEpisode[];
  files: MediaFile[];
}

export interface WantedEpisode {
  mediaItemId: number;
  episodeId: number;
  seriesTitle: string;
  seasonNumber: number;
  episodeNumber: number;
  episodeTitle: string;
  airDate: string | null;
  hasActiveDownload: boolean;
}

export interface WantedList {
  movies: MediaItem[];
  episodes: WantedEpisode[];
  unmonitoredMoviesWithoutFile: number;
  unmonitoredEpisodesWithoutFile: number;
  movieHasActiveDownload: Record<string, boolean>;
}

export interface QualityProfile {
  id: number;
  name: string;
  minResolution: number;
  cutoffResolution: number;
  allowWebSources: boolean;
  allowedSources?: string | null;
  minSizeMb?: number;
  maxSizeMb?: number;
  mustContain?: string | null;
  mustNotContain?: string | null;
  preferredWords?: string | null;
  upgradesAllowed?: boolean;
}

export interface MetadataResult {
  providerId: string;
  title: string;
  year: number | null;
  overview: string | null;
}

export interface MediaFile {
  path: string;
  sizeBytes: number;
  resolution: number | null;
  status: string;
  matchMethod: string;
}

export function formatBytes(sizeBytes: number): string {
  if (sizeBytes < 1024) return `${sizeBytes} B`;
  if (sizeBytes < 1024 * 1024) return `${(sizeBytes / 1024).toFixed(1)} KiB`;
  if (sizeBytes < 1024 * 1024 * 1024) return `${(sizeBytes / 1024 / 1024).toFixed(1)} MiB`;
  return `${(sizeBytes / 1024 / 1024 / 1024).toFixed(2)} GiB`;
}

export interface ConnectionTestResult {
  ok: boolean;
  service: string;
  name?: string;
  detail: string;
  categories?: { id: number; name: string }[];
  searchAvailable?: boolean;
  tvSearchAvailable?: boolean;
  movieSearchAvailable?: boolean;
  movieCategory?: string;
  movieCount?: number;
  tvCategory?: string;
  tvCount?: number;
  states?: { state: string; count: number }[];
  anyContentPath?: boolean;
  readableCount?: number;
  errorCount?: number;
  sampleTitles?: string[];
}

export interface EpisodeRow {
  id: number;
  seasonNumber: number;
  episodeNumber: number;
  title: string;
  airDate: string | null;
  monitored: boolean;
  hasFile: boolean;
}

export interface ReleaseResult {
  title: string;
  link: string;
  infoHash: string | null;
  size: number;
  seeders: number;
  indexer: string;
  resolution: number | null;
  source: string;
  accepted: boolean;
  score: number;
  reasons: string[];
  publishDateUtc: string | null;
}

// GET /indexers and GET /download-clients never return secrets — only hasKey/hasPassword flags
// and derived health status. lastTestedAt/lastSeenAt are null when never tested.
export interface Indexer {
  id: number;
  name: string;
  baseUrl: string;
  host: string;
  protocol: string;
  enabled: boolean;
  moviesEnabled: boolean;
  tvEnabled: boolean;
  priority: number;
  /** Opt-in: grab wanted items from this indexer's recent-releases feed. */
  rssSync?: boolean;
  /** False for indexer types without a recent-releases feed (native trackers). */
  rssSupported?: boolean;
  hasKey: boolean;
  healthStatus: string;
  lastTestedAt: string | null;
  lastError: string | null;
}

export interface DownloadClient {
  id: number;
  name: string;
  baseUrl: string;
  host: string;
  type: string;
  username: string;
  movieCategory: string;
  tvCategory: string;
  enabled: boolean;
  hasPassword: boolean;
  healthStatus: string;
  lastSeenAt: string | null;
  lastCheckedAt: string | null;
  lastError: string | null;
}

export interface IndexerSearchOutcome {
  id: number;
  name: string;
  status: string;
  resultCount: number;
  message: string | null;
}

export interface Job {
  id: number;
  mediaItemId: number | null;
  episodeId: number | null;
  mediaType: string;
  releaseTitle: string;
  status: string;
  progress: number;
  clientState: string;
  category: string;
  downloadClientId: number | null;
  clientName: string;
  downloadSpeedBps: number;
  etaSeconds: number;
  contentPath: string | null;
  hash: string | null;
  error: string | null;
  importFailed: boolean;
  importReady: boolean;
  /** Why automatic import last held this job, in plain words; null when it was not held. */
  importHoldReason?: string | null;
  importCheckedAt?: string | null;
  lastSeenAt: string | null;
  completedAt: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface QueueClient {
  id: number;
  name: string;
  enabled: boolean;
  lastSeenAt: string | null;
  lastError: string | null;
}

export interface QueueData {
  jobs: Job[];
  clients: QueueClient[];
}

export interface HistoryEntry {
  at: string;
  kind: string;
  title: string;
  jobId: number | null;
}

export interface Problem {
  kind: string;
  title: string;
  detail: string;
  jobId: number | null;
  clientId: number | null;
  actions: string[];
  /** Set when the problem can be dismissed; the server recomputes the rest from this key. */
  dismissKey?: string;
}

export interface ImportPlan {
  sourcePath: string;
  destinationPath: string | null;
  sizeBytes: number;
  lastWriteUtcTicks: number;
  mediaType: string;
  plannedAction: string;
  reason: string;
  destinationConflict: boolean;
  sameVolume: boolean;
  matchedEpisodeIds: number[];
  matchedEpisodeLabels: string[];
}

export interface ImportPreview {
  previewId: number;
  jobId: number;
  createdAt: string;
  plans: ImportPlan[];
  fingerprint: string;
}

export interface BackupCounts {
  mediaItems: number;
  qualityProfiles: number;
  libraryRoots: number;
  settingsKeys: number;
  indexers: number;
  downloadClients: number;
}

export interface BackupInfo {
  name: string;
  sizeBytes: number;
  createdUtc: string;
  /** "excluded": secrets scrubbed out. "encrypted": full backup, passphrase-encrypted. */
  secretsMode: "excluded" | "encrypted";
  appVersion: string | null;
  schemaMigration: string | null;
}

export interface BackupSchedule {
  enabled: boolean;
  intervalHours: number;
  retention: number;
  folder: string;
  lastSuccessUtc: string | null;
  lastError: string | null;
  nextDueUtc: string | null;
}

export interface BackupsData {
  schedule: BackupSchedule;
  backups: BackupInfo[];
  pendingRestore: boolean;
}

export interface RestorePreview {
  stagingId: string;
  secretsMode: "excluded" | "encrypted";
  appVersion: string;
  createdUtc: string;
  schemaMigration: string;
  archive: BackupCounts;
  current: BackupCounts;
  warnings: string[];
}

export interface ToolStatus {
  found: boolean;
  path: string | null;
  version: string | null;
  /** "settings" | "PATH" | "downloaded" */
  source: string | null;
  problem: string | null;
}

export interface FfmpegDownloadState {
  /** idle | downloading | verifying | extracting | done | failed */
  phase: string;
  bytesReceived: number;
  totalBytes: number | null;
  message: string | null;
  startedUtc: string | null;
  finishedUtc: string | null;
}

export interface ProbeBackfillState {
  running: boolean;
  total: number;
  done: number;
  failed: number;
  message: string | null;
  startedUtc: string | null;
  finishedUtc: string | null;
}

export interface FfmpegStatusData {
  tools: {
    ffmpeg: ToolStatus;
    ffprobe: ToolStatus;
    configuredPath: string | null;
    toolsFolder: string;
    downloadSupported: boolean;
    downloadUnsupportedReason: string | null;
    downloadSource: string;
    download: FfmpegDownloadState;
  };
  counts: { present: number; probed: number; unprobed: number; failed: number };
  backfill: ProbeBackfillState;
}

export interface ProbeFailure {
  mediaFileId: number;
  path: string;
  error: string;
  probedAtUtc: string | null;
}

export interface DuplicateFile {
  mediaFileId: number;
  path: string;
  sizeBytes: number;
  resolution: number | null;
  source: string | null;
  revision: number;
  videoCodec: string | null;
  videoWidth: number | null;
  videoHeight: number | null;
  bitrateBps: number | null;
  durationSeconds: number | null;
  probed: boolean;
  probeFailed: boolean;
  summary: string;
  recommendedKeep: boolean;
  exactDuplicate: boolean;
  exactDuplicateOfMediaFileId: number | null;
  removable: boolean;
  blockedReason: string | null;
  episodeIds: number[];
  coversMultipleEpisodes: boolean;
}

export interface DuplicateSet {
  key: string;
  kind: "movie" | "episode";
  mediaItemId: number;
  title: string;
  year: number | null;
  episodeId: number | null;
  seasonNumber: number | null;
  episodeNumber: number | null;
  episodeTitle: string | null;
  files: DuplicateFile[];
  reclaimableBytes: number;
  hasExactDuplicates: boolean;
}

export interface DuplicatesPreview {
  sets: DuplicateSet[];
  totalReclaimableBytes: number;
  setCount: number;
  quarantine: {
    folder: string | null;
    retentionDays: number;
    problem: string | null;
    heldCount: number;
    heldBytes: number;
  };
  seeding: {
    clientsChecked: number;
    unreachableClients: string[];
    warnings: string[];
  };
}

export interface DuplicateApplyResult {
  results: { mediaFileId: number; path: string; moved: boolean; quarantinePath: string | null; message: string }[];
  movedCount: number;
  skippedCount: number;
  reclaimedBytes: number;
}

export interface QuarantineEntry {
  id: number;
  mediaFileId: number;
  originalPath: string;
  quarantinePath: string;
  sizeBytes: number;
  reason: string;
  quarantinedAtUtc: string;
  purgeAfterUtc: string | null;
  filePresent: boolean;
}

export interface QuarantineList {
  folder: string | null;
  retentionDays: number;
  entries: QuarantineEntry[];
  totalBytes: number;
}


export interface ReencodeRule {
  mediaTypes: string;
  minSizeGb: number;
  sourceCodecs: string;
  includeRemux: boolean;
  targetCodec: string;
  quality: number;
  encoderPreference: string;
  maxHeight: number;
  minSavingsPercent: number;
  skipHdr: boolean;
  minBitrateMbps: number;
  concurrency: number;
  scheduleStartHour: number | null;
  scheduleEndHour: number | null;
}

export interface EncoderStatus {
  name: string;
  codec: string;
  kind: string;
  hardware: boolean;
  label: string;
  listed: boolean;
  tested: boolean;
  usable: boolean | null;
  testMessage: string | null;
  testSpeed: number | null;
  testedUtc: string | null;
}

export interface EncodersData {
  ffmpegFound: boolean;
  problem: string | null;
  hwaccels: string[];
  encoders: EncoderStatus[];
  autoHevcEncoder: string | null;
  autoAv1Encoder: string | null;
}

export interface ReencodePreviewFile {
  mediaFileId: number;
  path: string;
  title: string;
  mediaType: string;
  sizeBytes: number;
  videoCodec: string | null;
  videoWidth: number | null;
  videoHeight: number | null;
  bitrateBps: number | null;
  durationSeconds: number | null;
  source: string | null;
  estimatedOutputBytes: number;
  estimatedSavingsBytes: number;
  blockedReason: string | null;
}

export interface ReencodePreview {
  files: ReencodePreviewFile[];
  totalSizeBytes: number;
  totalEstimatedOutputBytes: number;
  totalEstimatedSavingsBytes: number;
  unprobedCount: number;
  probeFailedCount: number;
  excludedCounts: Record<string, number>;
  seeding: { clientsChecked: number; unreachableClients: string[]; warnings: string[] };
  resolvedEncoder: string | null;
  encoderProblem: string | null;
}

export interface ReencodeJob {
  id: number;
  mediaFileId: number;
  status: string;
  sourcePath: string;
  sourceSizeBytes: number;
  targetCodec: string;
  quality: number;
  encoder: string;
  maxHeight: number;
  minSavingsPercent: number;
  progressPercent: number;
  etaSeconds: number | null;
  outputPath: string | null;
  outputSizeBytes: number | null;
  quarantinePath: string | null;
  attempts: number;
  message: string | null;
  logTail: string | null;
  createdUtc: string;
  startedUtc: string | null;
  finishedUtc: string | null;
}

export interface ReencoderStatus {
  rule: ReencodeRule;
  queuePaused: boolean;
  inScheduleWindow: boolean;
  runningCount: number;
  encoders: EncodersData;
  jobs: ReencodeJob[];
}

export interface ReencodeEnqueueResult {
  jobIds: number[];
  skipped: { mediaFileId: number; message: string }[];
  message: string;
}

/** Multipart POST (restore preview upload). Same auth and error shape as api(). */
export async function apiUpload<T = unknown>(path: string, form: FormData): Promise<T> {
  const headers: Record<string, string> = { Accept: "application/json" };
  const token = getToken();
  if (token) headers.Authorization = `Bearer ${token}`;
  const res = await fetch(path, { method: "POST", headers, body: form });
  const text = await res.text();
  const data = text ? JSON.parse(text) : undefined;
  if (!res.ok) {
    if (res.status === 401) setToken(null);
    throw new ApiError(res.status, data?.error ?? `Request failed (${res.status})`, data);
  }
  return data as T;
}

/** Downloads a backup archive through the authenticated API and saves it via a blob URL. */
export async function apiDownload(path: string, filename: string): Promise<void> {
  const headers: Record<string, string> = {};
  const token = getToken();
  if (token) headers.Authorization = `Bearer ${token}`;
  const res = await fetch(path, { headers });
  if (!res.ok) {
    if (res.status === 401) setToken(null);
    throw new ApiError(res.status, `Download failed (${res.status})`);
  }
  const blob = await res.blob();
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = filename;
  a.click();
  URL.revokeObjectURL(url);
}
