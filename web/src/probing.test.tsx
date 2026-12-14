import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { Settings } from "./pages";
import { setToken } from "./api";

// Settings > Media Probing: detection status, the fixed-source Download ffmpeg button with
// polled progress, the backfill trigger with progress, and the probe-failure health list.
// Fetch is mocked with a small state machine so polling sees phases change.

interface Call { method: string; path: string; body?: unknown }
let calls: Call[];
let found: boolean;
let downloadPhase: string;
let downloadPolls: number;
let backfillRunning: boolean;
let backfillPolls: number;

const tool = (name: string) => found
  ? { found: true, path: `/config/tools/ffmpeg/${name}`, version: `${name} version 7.1-test`, source: "settings", problem: null }
  : { found: false, path: null, version: null, source: null, problem: null };

function statusData() {
  return {
    tools: {
      ffmpeg: tool("ffmpeg"),
      ffprobe: tool("ffprobe"),
      configuredPath: found ? "/config/tools/ffmpeg" : null,
      toolsFolder: "/config/tools/ffmpeg",
      downloadSupported: true,
      downloadUnsupportedReason: null,
      downloadSource: "BtbN FFmpeg-Builds (github.com/BtbN/FFmpeg-Builds), static GPL build, SHA-256 verified",
      download: {
        phase: downloadPhase,
        bytesReceived: downloadPhase === "downloading" ? 50 * 1024 * 1024 : 0,
        totalBytes: 100 * 1024 * 1024,
        message: downloadPhase === "done" ? "ffmpeg and ffprobe installed to /config/tools/ffmpeg" : null,
        startedUtc: null, finishedUtc: null,
      },
    },
    counts: { present: 10, probed: 6, unprobed: 3, failed: 1 },
    backfill: {
      running: backfillRunning,
      total: 3, done: backfillRunning ? 1 : 3, failed: 0,
      message: backfillRunning ? null : (backfillPolls > 0 ? "Probed 3 file(s)." : null),
      startedUtc: null, finishedUtc: null,
    },
  };
}

function fakeFetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const path = String(input);
  const method = init?.method ?? "GET";
  calls.push({ method, path, body: init?.body ? JSON.parse(String(init.body)) : undefined });
  const key = `${method} ${path}`;
  let body: unknown;
  let status = 200;
  if (key === "GET /api/tools/ffmpeg") {
    if (downloadPhase === "downloading" && ++downloadPolls >= 3) {
      downloadPhase = "done";
      found = true;
    }
    if (backfillRunning && ++backfillPolls >= 3) backfillRunning = false;
    body = statusData();
  } else if (key === "GET /api/tools/probe/failures") {
    body = {
      count: 1,
      failures: [{
        mediaFileId: 7, path: "/media/corrupt.mkv",
        error: "Invalid data found when processing input", probedAtUtc: "2026-12-13T21:00:00Z",
      }],
    };
  } else if (key === "POST /api/tools/ffmpeg/download") {
    downloadPhase = "downloading";
    downloadPolls = 0;
    status = 202;
    body = statusData().tools.download;
  } else if (key === "POST /api/tools/probe/backfill") {
    backfillRunning = true;
    backfillPolls = 0;
    status = 202;
    body = statusData().backfill;
  } else if (key === "PUT /api/tools/ffmpeg/path") {
    body = statusData();
  } else {
    status = 404;
    body = { error: `unexpected ${key}` };
  }
  return Promise.resolve(new Response(JSON.stringify(body), {
    status, headers: { "Content-Type": "application/json" },
  }));
}

beforeEach(() => {
  calls = [];
  found = false;
  downloadPhase = "idle";
  downloadPolls = 0;
  backfillRunning = false;
  backfillPolls = 0;
  localStorage.clear();
  setToken("test-session-token");
  vi.stubGlobal("fetch", fakeFetch);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  setToken(null);
});

describe("media probing settings", () => {
  it("shows not-found status, the fixed download source, and probe failures", async () => {
    render(<Settings initialSection="probing" />);
    await screen.findByRole("heading", { name: "Media Probing" });
    expect(await screen.findByText(/ffmpeg:/)).toBeTruthy();
    expect(screen.getAllByText(/not found/).length).toBeGreaterThanOrEqual(2);
    expect(screen.getByText(/BtbN FFmpeg-Builds/)).toBeTruthy();
    expect(screen.getByText(/There is no download URL to configure/)).toBeTruthy();
    expect(screen.getByRole("button", { name: "Download ffmpeg" })).toBeTruthy();
    // Backfill needs ffprobe first.
    const backfill = screen.getByRole("button", { name: "Probe unprobed files" }) as HTMLButtonElement;
    expect(backfill.disabled).toBe(true);
    expect(screen.getByText(/ffprobe is needed first/)).toBeTruthy();
    // Counts and the health list.
    expect(screen.getByText(/10 file\(s\) in the library: 6 probed, 3 unprobed/)).toBeTruthy();
    expect(await screen.findByText("/media/corrupt.mkv")).toBeTruthy();
    expect(screen.getByText("Invalid data found when processing input")).toBeTruthy();
  });

  it("downloads ffmpeg with polled progress until installed", async () => {
    render(<Settings initialSection="probing" />);
    fireEvent.click(await screen.findByRole("button", { name: "Download ffmpeg" }));
    expect(await screen.findByText(/Downloading ffmpeg… 50\.0 MiB of 100\.0 MiB/)).toBeTruthy();
    expect(await screen.findByText(/ffmpeg and ffprobe installed to \/config\/tools\/ffmpeg/, {}, { timeout: 5000 })).toBeTruthy();
    expect(await screen.findByText(/ffmpeg version 7\.1-test/)).toBeTruthy();
    expect(calls.some((c) => c.method === "POST" && c.path === "/api/tools/ffmpeg/download")).toBe(true);
    // No URL is ever sent: the source is fixed on the server.
    const post = calls.find((c) => c.path === "/api/tools/ffmpeg/download");
    expect(post?.body).toBeUndefined();
  });

  it("runs the backfill with progress when ffprobe is present", async () => {
    found = true;
    render(<Settings initialSection="probing" />);
    await screen.findByText(/ffprobe version 7\.1-test/);
    expect(screen.queryByRole("button", { name: "Download ffmpeg" })).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Probe unprobed files" }));
    expect(await screen.findByText(/Probing… 1 of 3 file\(s\)/)).toBeTruthy();
    expect(await screen.findByText("Probed 3 file(s).", {}, { timeout: 5000 })).toBeTruthy();
    const post = calls.find((c) => c.method === "POST" && c.path === "/api/tools/probe/backfill");
    expect(post?.body).toEqual({ retryFailed: false });
  });

  it("saves a folder override", async () => {
    render(<Settings initialSection="probing" />);
    const input = await screen.findByLabelText("ffmpeg folder");
    fireEvent.change(input, { target: { value: "/usr/local/ffmpeg/bin" } });
    fireEvent.click(screen.getByRole("button", { name: "Save folder" }));
    await waitFor(() => expect(calls.some((c) => c.method === "PUT")).toBe(true));
    const put = calls.find((c) => c.method === "PUT" && c.path === "/api/tools/ffmpeg/path");
    expect(put?.body).toEqual({ path: "/usr/local/ffmpeg/bin" });
    expect(await screen.findByText(/ffmpeg folder saved/)).toBeTruthy();
  });
});
