import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { Duplicates } from "./duplicates";
import { setToken } from "./api";

// Duplicates page: preview rendering (keep recommendation, exact-dup badge, blocked
// reasons, reclaimable totals), flipping the keep choice, confirm -> apply with the
// preview's path+size per file, per-file results, quarantine undo, retention save and
// the fenced purge. Fetch is mocked; request shapes are asserted for real.

interface Call { method: string; path: string; body?: unknown }
let calls: Call[];
let applied: boolean;

const file = (over: Record<string, unknown>) => ({
  mediaFileId: 1, path: "/media/Dune.2021.2160p.BluRay.x265.mkv", sizeBytes: 8_000_000_000,
  resolution: 2160, source: "bluray", revision: 1, videoCodec: "hevc",
  videoWidth: 3840, videoHeight: 2160, bitrateBps: 20_000_000, durationSeconds: 9360,
  probed: true, probeFailed: false, summary: "2160p hevc · bluray · 7.5 GB",
  recommendedKeep: true, exactDuplicate: false, exactDuplicateOfMediaFileId: null,
  removable: true, blockedReason: null, episodeIds: [], coversMultipleEpisodes: false,
  ...over,
});

const previewData = () => ({
  sets: applied ? [] : [
    {
      key: "movie:1", kind: "movie", mediaItemId: 1, title: "Dune", year: 2021,
      episodeId: null, seasonNumber: null, episodeNumber: null, episodeTitle: null,
      reclaimableBytes: 1_500_000_000, hasExactDuplicates: true,
      files: [
        file({}),
        file({
          mediaFileId: 2, path: "/media/Dune.2021.1080p.WEB-DL.x264.mkv", sizeBytes: 1_500_000_000,
          resolution: 1080, source: "webdl", videoCodec: "h264", videoWidth: 1920, videoHeight: 1080,
          summary: "1080p h264 · webdl · 1.4 GB", recommendedKeep: false,
          exactDuplicate: true, exactDuplicateOfMediaFileId: 3,
        }),
        file({
          mediaFileId: 3, path: "/torrents/Dune.2021.1080p.WEB-DL.x264.mkv", sizeBytes: 1_500_000_000,
          resolution: 1080, source: "webdl", videoCodec: "h264", videoWidth: 1920, videoHeight: 1080,
          summary: "1080p h264 · webdl · 1.4 GB", recommendedKeep: false,
          exactDuplicate: true, exactDuplicateOfMediaFileId: 2,
          removable: false, blockedReason: "Still seeding in qbit (uploading) — never touched",
        }),
      ],
    },
  ],
  totalReclaimableBytes: applied ? 0 : 1_500_000_000,
  setCount: applied ? 0 : 1,
  quarantine: { folder: "/media/.recycle", retentionDays: 30, problem: null, heldCount: 1, heldBytes: 700_000_000 },
  seeding: { clientsChecked: 1, unreachableClients: [], warnings: [] },
});

const quarantineData = () => ({
  folder: "/media/.recycle",
  retentionDays: 30,
  totalBytes: 700_000_000,
  entries: [
    {
      id: 9, mediaFileId: 5, originalPath: "/media/Arrival.2016.720p.mkv",
      quarantinePath: "/media/.recycle/2026-12-01/Arrival.2016.720p.mkv", sizeBytes: 700_000_000,
      reason: "Duplicate of Arrival (2016) — removed 720p · webdl · 0.7 GB",
      quarantinedAtUtc: "2026-12-01T12:00:00Z", purgeAfterUtc: "2026-12-31T12:00:00Z",
      filePresent: true,
    },
  ],
});

function fakeFetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const path = String(input);
  const method = init?.method ?? "GET";
  calls.push({ method, path, body: init?.body ? JSON.parse(String(init.body)) : undefined });
  const key = `${method} ${path}`;
  const routes: Record<string, unknown> = {
    "GET /api/duplicates": previewData(),
    "GET /api/duplicates/quarantine": quarantineData(),
    "POST /api/duplicates/apply": {
      results: [{
        mediaFileId: 2, path: "/media/Dune.2021.1080p.WEB-DL.x264.mkv", moved: true,
        quarantinePath: "/media/.recycle/2026-12-13/Dune.2021.1080p.WEB-DL.x264.mkv",
        message: "Moved to quarantine (1080p h264 · webdl · 1.4 GB). Undo is available from the quarantine list.",
      }],
      movedCount: 1, skippedCount: 0, reclaimedBytes: 1_500_000_000,
    },
    "POST /api/duplicates/quarantine/9/undo": { ...quarantineData().entries[0], filePresent: false },
    "PUT /api/duplicates/quarantine/retention": { retentionDays: 0 },
    "POST /api/duplicates/quarantine/purge": {
      purgedCount: 0, purgedBytes: 0, retentionDays: 30,
      message: "Nothing in quarantine is past the 30-day retention yet.",
    },
  };
  if (key === "POST /api/duplicates/apply") applied = true;
  const body = routes[key];
  return Promise.resolve(new Response(JSON.stringify(body ?? { error: `unexpected ${key}` }), {
    status: body ? 200 : 404,
    headers: { "Content-Type": "application/json" },
  }));
}

beforeEach(() => {
  calls = [];
  applied = false;
  setToken("test-token");
  vi.stubGlobal("fetch", vi.fn(fakeFetch));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); setToken(null); });

describe("Duplicates page", () => {
  it("renders the preview with keep recommendation, exact badge, blocked reason and totals", async () => {
    render(<Duplicates />);
    expect(await screen.findByText("Dune (2021)")).toBeTruthy();
    expect(screen.getByText(/1 duplicate set\(s\)/)).toBeTruthy();
    expect(screen.getByText("recommended")).toBeTruthy();
    expect(screen.getAllByText("exact duplicate").length).toBeGreaterThan(0);
    expect(screen.getByText(/Still seeding in qbit/)).toBeTruthy();
    // Recommended keep is selected; the removable duplicate is ticked for removal;
    // the seeding copy cannot be ticked.
    const keep = screen.getByLabelText("Keep Dune.2021.2160p.BluRay.x265.mkv") as HTMLInputElement;
    expect(keep.checked).toBe(true);
    const removes = screen.getAllByLabelText("Remove Dune.2021.1080p.WEB-DL.x264.mkv") as HTMLInputElement[];
    expect(removes).toHaveLength(2);
    expect(removes[0].checked).toBe(true);
    expect(removes[0].disabled).toBe(false);
    expect(removes[1].disabled).toBe(true);
  });

  it("flipping the keep choice reticks removals, and apply sends preview path+size after confirm", async () => {
    render(<Duplicates />);
    await screen.findByText("Dune (2021)");

    // Two files share the 1080p basename (library + seeding torrent copy); the first
    // radio is the library copy. Flipping keep to it unticks its removal and ticks
    // the previously recommended file instead.
    const keepRadios = screen.getAllByLabelText("Keep Dune.2021.1080p.WEB-DL.x264.mkv") as HTMLInputElement[];
    fireEvent.click(keepRadios[0]);
    const remove2160 = screen.getByLabelText("Remove Dune.2021.2160p.BluRay.x265.mkv") as HTMLInputElement;
    expect(remove2160.checked).toBe(true);
    const remove1080 = screen.getAllByLabelText("Remove Dune.2021.1080p.WEB-DL.x264.mkv") as HTMLInputElement[];
    expect(remove1080[0].checked).toBe(false);
    // Flip back to the recommended keep before applying.
    fireEvent.click(screen.getByLabelText("Keep Dune.2021.2160p.BluRay.x265.mkv"));
    expect((screen.getAllByLabelText("Remove Dune.2021.1080p.WEB-DL.x264.mkv") as HTMLInputElement[])[0].checked).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Move selected to quarantine" }));
    expect(await screen.findByText("Move duplicates to quarantine?")).toBeTruthy();
    // Nothing sent before the explicit confirm.
    expect(calls.some((c) => c.path === "/api/duplicates/apply")).toBe(false);
    fireEvent.click(screen.getByRole("button", { name: "Move to quarantine" }));

    await waitFor(() => expect(screen.getByText(/Moved 1 file\(s\) to quarantine/)).toBeTruthy());
    const apply = calls.find((c) => c.path === "/api/duplicates/apply");
    expect(apply?.body).toEqual({
      confirmed: true,
      removals: [{ mediaFileId: 2, path: "/media/Dune.2021.1080p.WEB-DL.x264.mkv", sizeBytes: 1_500_000_000 }],
    });
    expect(screen.getByText("quarantined")).toBeTruthy();
  });

  it("quarantine list supports undo, retention save and fenced purge", async () => {
    render(<Duplicates />);
    expect(await screen.findByText("/media/Arrival.2016.720p.mkv")).toBeTruthy();
    expect(screen.getByText(/hard-deleted by the retention purge/)).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(screen.getByText(/Moved back to \/media\/Arrival/)).toBeTruthy());
    expect(calls.some((c) => c.method === "POST" && c.path === "/api/duplicates/quarantine/9/undo")).toBe(true);

    const retention = screen.getByLabelText("Retention days") as HTMLInputElement;
    fireEvent.change(retention, { target: { value: "0" } });
    fireEvent.click(screen.getByRole("button", { name: "Save retention" }));
    await waitFor(() => expect(screen.getByText(/never purge/)).toBeTruthy());
    expect(calls.find((c) => c.path === "/api/duplicates/quarantine/retention")?.body).toEqual({ days: 0 });

    fireEvent.click(screen.getByRole("button", { name: "Purge past retention now" }));
    expect(await screen.findByText("Purge quarantined files past retention?")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Purge past retention" }));
    await waitFor(() => expect(screen.getByText(/Nothing in quarantine is past/)).toBeTruthy());
    expect(calls.find((c) => c.path === "/api/duplicates/quarantine/purge")?.body).toEqual({ confirmed: true });
  });
});
