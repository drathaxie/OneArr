import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { LibraryPanel } from "./library";
import { setToken } from "./api";

// Bulk catalog creation from unmatched files: the panel sits at the top of the plan (not buried
// under the unmatched list), the plan list is capped but the counts are true, preselected groups
// arrive chosen, ambiguous groups start on Skip, and apply sends the operator's choices with each
// group's sample path for the folder stamp, then refreshes the scan preview automatically.

const applyBodies: unknown[] = [];
let previewScans = 0;

function fakeFetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const path = String(input);
  const method = init?.method ?? "GET";
  const routes: Record<string, unknown> = {
    "GET /api/library/status": {
      windows: true,
      automation: { allowed: false, reason: "unmatched files are not acknowledged" },
      roots: [
        { id: 1, mediaType: "Movie", path: "D:\\Media\\Movies", label: null, lastState: "Accessible", lastMessage: null, lastSuccessfulScanUtc: null },
        { id: 2, mediaType: "Series", path: "D:\\Media\\TV", label: null, lastState: "Accessible", lastMessage: null, lastSuccessfulScanUtc: null },
      ],
      mappings: [],
    },
    "POST /api/library/preview": {
      planId: 9,
      plan: {
        roots: [{ id: 1, path: "D:\\Media\\Movies", state: "Accessible", message: null, filesFound: 5, skippedReparsePoints: 0, unreadableFolders: 0, complete: true, incompleteReason: null }],
        links: [],
        missing: [],
        unknown: [],
        ambiguous: [],
        // One listed file, five in truth: the review list is capped, the count is not.
        unmatched: [{ path: "D:\\Media\\Movies\\Dune (2021)\\Dune.mkv", reason: "No catalog movie titled 'Dune (2021)'", mediaType: "Movie", suggestedTitle: "Dune", suggestedYear: 2021 }],
        alreadyLinked: 0,
        filesUnderUnavailableRoots: 0,
        ignoredCount: 0,
        ambiguousCount: 0,
        unmatchedCount: 5,
        complete: true,
        warnings: [],
      },
    },
    "GET /api/media?type=movie": [],
    "GET /api/media?type=series": [],
    "POST /api/library/unmatched/preview": {
      groups: [
        {
          mediaType: "Movie", title: "Dune", year: 2021, rootFolder: "D:\\Media\\Movies", fileCount: 2,
          samplePath: "D:\\Media\\Movies\\Dune (2021)\\Dune.mkv", tmdbId: null,
          candidates: [
            { providerId: "841", title: "Dune", year: 1984, overview: null, posterPath: null },
            { providerId: "438631", title: "Dune", year: 2021, overview: null, posterPath: null },
          ],
          preselectedProviderId: "438631", error: null,
        },
        {
          mediaType: "Series", title: "Show", year: null, rootFolder: "D:\\Media\\TV", fileCount: 2,
          samplePath: "D:\\Media\\TV\\Show\\Season 01\\Show - S01E01.mkv", tmdbId: null,
          candidates: [
            { providerId: "95396", title: "Show", year: 2011, overview: null, posterPath: null },
            { providerId: "12345", title: "Show", year: 2020, overview: null, posterPath: null },
          ],
          preselectedProviderId: null, error: null,
        },
      ],
      unmatchedFileCount: 5,
      unidentifiableCount: 1,
      unidentifiableSamples: [{ path: "D:\\Media\\TV\\Show\\notes.mkv", reason: "No season and episode number (S01E01) in the file name" }],
    },
    "POST /api/library/unmatched/apply": {
      added: 1, existing: 1, failed: 0, addedTitles: ["Dune"], existingTitles: ["Show"], failures: [],
    },
  };
  const body = routes[`${method} ${path}`];
  if (body === undefined) return Promise.resolve(new Response(JSON.stringify({ error: `unexpected ${method} ${path}` }), { status: 404, headers: { "Content-Type": "application/json" } }));
  if (path === "/api/library/unmatched/apply") applyBodies.push(JSON.parse(String(init?.body)));
  if (path === "/api/library/preview") previewScans++;
  return Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } }));
}

beforeEach(() => {
  applyBodies.length = 0;
  previewScans = 0;
  localStorage.clear();
  setToken("test-session-token");
  vi.stubGlobal("fetch", fakeFetch);
  vi.stubGlobal("confirm", () => true);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  setToken(null);
});

describe("bulk catalog creation from unmatched files", () => {
  it("shows true counts, preselects exact matches, skips ambiguous groups, and applies the choices", async () => {
    render(<LibraryPanel showMappings={false} />);
    fireEvent.click(await screen.findByRole("button", { name: "Preview scan" }));

    // True count, not the capped list length, in both the summary and the acknowledgement.
    expect((await screen.findAllByText(/5 unmatched/)).length).toBeGreaterThanOrEqual(2);
    expect(screen.getByLabelText(/I have reviewed the 5 unmatched file/)).toBeTruthy();

    // The bulk panel is at the top of the plan, before the unmatched file list.
    const buildButton = screen.getByRole("button", { name: "Build catalog from unmatched files" });
    const unmatchedHeading = screen.getByRole("heading", { name: "Unmatched (not linked)" });
    expect(buildButton.compareDocumentPosition(unmatchedHeading) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();

    fireEvent.click(buildButton);
    await screen.findByText(/title\(s\) from 5 unmatched file\(s\)/);
    expect(screen.getByText(/1 file\(s\) cannot be identified/)).toBeTruthy();

    const dune = screen.getByLabelText("Match for Dune") as HTMLSelectElement;
    const show = screen.getByLabelText("Match for Show") as HTMLSelectElement;
    expect(dune.value).toBe("438631");
    expect(show.value).toBe("");

    // Only the preselected group would be created until the operator chooses for the other.
    expect(screen.getByRole("button", { name: "Create 1 catalog entry" })).toBeTruthy();
    fireEvent.change(show, { target: { value: "95396" } });
    fireEvent.click(screen.getByRole("button", { name: "Create 2 catalog entries" }));

    await screen.findByText(/Added 1, already in the catalog 1, failed 0/);
    expect(applyBodies).toEqual([{
      selections: [
        { type: "movie", providerId: "438631", rootFolder: "D:\\Media\\Movies", samplePath: "D:\\Media\\Movies\\Dune (2021)\\Dune.mkv" },
        { type: "series", providerId: "95396", rootFolder: "D:\\Media\\TV", samplePath: "D:\\Media\\TV\\Show\\Season 01\\Show - S01E01.mkv" },
      ],
      monitored: true,
    }]);
    // The scan preview refreshed on its own after creating entries: initial preview + rescan.
    expect(previewScans).toBe(2);
    expect(screen.getByRole("button", { name: "Run scan preview again" })).toBeTruthy();
  });
});
