import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { LibraryPanel } from "./library";
import { setToken } from "./api";

// Regression: a fresh catalog after a reformat scans as all-unmatched with 0 links
// and 0 missing. Apply was gated on selected changes alone, so the acknowledgement
// checkbox could never be submitted and automatic grabbing stayed paused forever.

const applyBodies: unknown[] = [];

function fakeFetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const path = String(input);
  const method = init?.method ?? "GET";
  const routes: Record<string, unknown> = {
    "GET /api/library/status": {
      windows: true,
      automation: { allowed: false, reason: "unmatched files are not acknowledged" },
      roots: [{ id: 1, mediaType: "Movie", path: "D:\\Media\\Movies", label: null, lastState: "Accessible", lastMessage: null, lastSuccessfulScanUtc: null }],
      mappings: [],
    },
    "POST /api/library/preview": {
      planId: 7,
      plan: {
        roots: [{ id: 1, path: "D:\\Media\\Movies", state: "Accessible", message: null, filesFound: 1, skippedReparsePoints: 0, unreadableFolders: 0, complete: true, incompleteReason: null }],
        links: [],
        missing: [],
        unknown: [],
        ambiguous: [],
        unmatched: [{ path: "D:\\Media\\Movies\\Dune (2021)\\Dune.2021.1080p.mkv", reason: "No catalog movie titled 'Dune (2021)'", mediaType: "Movie", suggestedTitle: "Dune", suggestedYear: 2021 }],
        alreadyLinked: 0,
        filesUnderUnavailableRoots: 0,
        ignoredCount: 0,
        complete: true,
        warnings: [],
      },
    },
    "GET /api/media?type=movie": [],
    "GET /api/media?type=series": [],
    "POST /api/library/plans/7/apply": {
      linked: 0, relinked: 0, markedMissing: 0, markedUnknown: 0, markedInaccessible: 0,
      reviewedItems: 0, complete: true, skipped: [],
      automation: { allowed: true, reason: "Library reconciled and every folder is reachable" },
    },
  };
  const body = routes[`${method} ${path}`];
  if (body === undefined) return Promise.resolve(new Response(JSON.stringify({ error: `unexpected ${method} ${path}` }), { status: 404, headers: { "Content-Type": "application/json" } }));
  if (path.endsWith("/apply")) applyBodies.push(JSON.parse(String(init?.body)));
  return Promise.resolve(new Response(JSON.stringify(body), { status: 200, headers: { "Content-Type": "application/json" } }));
}

beforeEach(() => {
  applyBodies.length = 0;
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

describe("library scan apply with only unmatched files", () => {
  it("lets the acknowledgement be applied when there are 0 changes", async () => {
    render(<LibraryPanel showMappings={false} />);
    fireEvent.click(await screen.findByRole("button", { name: "Preview scan" }));

    const apply = await screen.findByRole("button", { name: "Apply 0 change(s)" });
    expect((apply as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(screen.getByLabelText(/I have reviewed the 1 unmatched file/));
    const acknowledgeApply = screen.getByRole("button", { name: "Apply acknowledgement (0 changes)" });
    expect((acknowledgeApply as HTMLButtonElement).disabled).toBe(false);

    fireEvent.click(acknowledgeApply);
    await screen.findByText(/Automatic grabbing: Library reconciled/);
    expect(applyBodies).toEqual([{ excludePaths: [], acknowledgeUnmatched: true }]);
  });
});
