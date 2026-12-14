import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { Reencoder } from "./reencoder";
import { setToken } from "./api";

// Re-encoder page: encoder capability with test verdicts (listed is not usable), rule form,
// preview with labelled estimates and blocked reasons, confirm -> enqueue with preview
// path+size, and queue operations. Fetch is mocked; request shapes are asserted for real.

interface Call { method: string; path: string; body?: any }
let calls: Call[];
let nvencTested: boolean;
let enqueued: boolean;

const rule = {
  mediaTypes: "all", minSizeGb: 8, sourceCodecs: "h264,vc1,mpeg2video,mpeg4",
  includeRemux: true, targetCodec: "hevc", quality: 20, encoderPreference: "auto",
  maxHeight: 0, minSavingsPercent: 15, skipHdr: true, minBitrateMbps: 0,
  concurrency: 1, scheduleStartHour: null, scheduleEndHour: null,
};

const encoder = (over: Record<string, unknown>) => ({
  name: "libx265", codec: "hevc", kind: "video", hardware: false,
  label: "HEVC · libx265 (software)", listed: true, tested: false, usable: null,
  testMessage: null, testSpeed: null, testedUtc: null, ...over,
});

const statusData = () => ({
  rule,
  queuePaused: false,
  inScheduleWindow: true,
  runningCount: enqueued ? 1 : 0,
  encoders: {
    ffmpegFound: true,
    problem: null,
    hwaccels: ["cuda"],
    autoHevcEncoder: "libx265",
    autoAv1Encoder: "libsvtav1",
    encoders: [
      encoder({
        name: "hevc_nvenc", hardware: true, label: "HEVC · NVIDIA NVENC",
        tested: nvencTested, usable: nvencTested ? false : null,
        testMessage: nvencTested ? "Not usable on this machine: Cannot load libcuda.so.1" : null,
      }),
      encoder({}),
      encoder({ name: "libsvtav1", codec: "av1", label: "AV1 · SVT-AV1 (software)" }),
      encoder({ name: "copy", codec: "copy", kind: "copy", label: "Stream copy (no re-encode)", usable: true }),
    ],
  },
  jobs: enqueued ? [{
    id: 7, mediaFileId: 1, status: "Running",
    sourcePath: "/media/Dune.2021.2160p.BluRay.REMUX.x264.mkv", sourceSizeBytes: 40_000_000_000,
    targetCodec: "hevc", quality: 20, encoder: "libx265", maxHeight: 0, minSavingsPercent: 15,
    progressPercent: 42, etaSeconds: 1800, outputPath: null, outputSizeBytes: null,
    quarantinePath: null, attempts: 1, message: null, logTail: null,
    createdUtc: "2026-12-13T21:00:00Z", startedUtc: "2026-12-13T21:01:00Z", finishedUtc: null,
  }] : [],
});

const previewData = () => ({
  files: [
    {
      mediaFileId: 1, path: "/media/Dune.2021.2160p.BluRay.REMUX.x264.mkv",
      title: "Dune (2021)", mediaType: "movie", sizeBytes: 40_000_000_000,
      videoCodec: "h264", videoWidth: 3840, videoHeight: 2160, bitrateBps: 60_000_000,
      durationSeconds: 9360, source: "remux",
      estimatedOutputBytes: 14_000_000_000, estimatedSavingsBytes: 26_000_000_000,
      blockedReason: null,
    },
    {
      mediaFileId: 2, path: "/torrents/Arrival.2016.1080p.BluRay.x264.mkv",
      title: "Arrival (2016)", mediaType: "movie", sizeBytes: 12_000_000_000,
      videoCodec: "h264", videoWidth: 1920, videoHeight: 1080, bitrateBps: 18_000_000,
      durationSeconds: 6960, source: "bluray",
      estimatedOutputBytes: 4_000_000_000, estimatedSavingsBytes: 8_000_000_000,
      blockedReason: "Still seeding in qbit (uploading) — never touched",
    },
  ],
  totalSizeBytes: 40_000_000_000,
  totalEstimatedOutputBytes: 14_000_000_000,
  totalEstimatedSavingsBytes: 26_000_000_000,
  unprobedCount: 3,
  probeFailedCount: 0,
  excludedCounts: { "already hevc at a sane bitrate": 5 },
  seeding: { clientsChecked: 1, unreachableClients: [], warnings: [] },
  resolvedEncoder: "libx265",
  encoderProblem: null,
});

function fakeFetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const path = String(input);
  const method = init?.method ?? "GET";
  calls.push({ method, path, body: init?.body ? JSON.parse(String(init.body)) : undefined });
  const key = `${method} ${path}`;
  const routes: Record<string, unknown> = {
    "GET /api/reencoder": statusData(),
    "POST /api/reencoder/preview": previewData(),
    "POST /api/reencoder/enqueue": { jobIds: [7], skipped: [], message: "Queued 1 encode(s) with libx265." },
    "POST /api/reencoder/encoders/hevc_nvenc/test": {
      ...encoder({ name: "hevc_nvenc", hardware: true, label: "HEVC · NVIDIA NVENC" }),
      tested: true, usable: false,
      testMessage: "Not usable on this machine: Cannot load libcuda.so.1",
    },
    "PUT /api/reencoder/rule": rule,
    "POST /api/reencoder/queue/pause": { queuePaused: true },
    "POST /api/reencoder/jobs/7/pause": { id: 7, status: "Running" },
  };
  if (key === "POST /api/reencoder/encoders/hevc_nvenc/test") nvencTested = true;
  if (key === "POST /api/reencoder/enqueue") enqueued = true;
  const body = routes[key];
  return Promise.resolve(new Response(JSON.stringify(body ?? { error: `unexpected ${key}` }), {
    status: body ? 200 : 404,
    headers: { "Content-Type": "application/json" },
  }));
}

beforeEach(() => {
  calls = [];
  nvencTested = false;
  enqueued = false;
  setToken("test-token");
  vi.stubGlobal("fetch", vi.fn(fakeFetch));
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); setToken(null); });

describe("Re-encoder page", () => {
  it("shows encoder capability honestly and a failed test marks NVENC not usable", async () => {
    render(<Reencoder />);
    expect(await screen.findByText(/HEVC · NVIDIA NVENC/)).toBeTruthy();
    expect(screen.getByText("untested hardware")).toBeTruthy();
    expect(screen.getByText(/Auto picks the first test-proven hardware encoder/)).toBeTruthy();

    fireEvent.click(screen.getByLabelText("Test encode with hevc_nvenc"));
    expect(await screen.findByText("not usable here")).toBeTruthy();
    expect(screen.getAllByText(/Cannot load libcuda/).length).toBeGreaterThan(0);
    expect(calls.some((c) => c.method === "POST" && c.path === "/api/reencoder/encoders/hevc_nvenc/test")).toBe(true);
  });

  it("previews matches with estimates and blocked reasons, then confirms before enqueue", async () => {
    render(<Reencoder />);
    await screen.findByText(/HEVC · NVIDIA NVENC/);

    fireEvent.click(screen.getByRole("button", { name: "Preview matches" }));
    expect(await screen.findByText(/Preview — 2 matching file\(s\)/)).toBeTruthy();
    expect(screen.getByText(/Still seeding in qbit/)).toBeTruthy();
    expect(screen.getByText(/3 present file\(s\) are unprobed and excluded/)).toBeTruthy();
    expect(screen.getByText(/5 excluded: already hevc at a sane bitrate/)).toBeTruthy();
    expect(screen.getAllByText(/\(estimate\)/).length).toBeGreaterThan(0);

    // The seeding file cannot be ticked; the remux is ticked by default.
    const seedingBox = screen.getByLabelText("Queue Arrival.2016.1080p.BluRay.x264.mkv") as HTMLInputElement;
    expect(seedingBox.disabled).toBe(true);
    const remuxBox = screen.getByLabelText("Queue Dune.2021.2160p.BluRay.REMUX.x264.mkv") as HTMLInputElement;
    expect(remuxBox.checked).toBe(true);

    // Preview alone enqueues nothing.
    expect(calls.some((c) => c.path === "/api/reencoder/enqueue")).toBe(false);

    fireEvent.click(screen.getByRole("button", { name: /Queue 1 encode/ }));
    expect(await screen.findByText("Queue these encodes?")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Queue encodes" }));

    await waitFor(() => expect(screen.getByText(/Queued 1 encode\(s\) with libx265/)).toBeTruthy());
    const enqueue = calls.find((c) => c.path === "/api/reencoder/enqueue");
    expect(enqueue?.body.confirmed).toBe(true);
    expect(enqueue?.body.selections).toEqual([{
      mediaFileId: 1,
      path: "/media/Dune.2021.2160p.BluRay.REMUX.x264.mkv",
      sizeBytes: 40_000_000_000,
    }]);
    expect(enqueue?.body.rule.targetCodec).toBe("hevc");
  });

  it("rule edits clear the preview and save sends the edited rule", async () => {
    render(<Reencoder />);
    await screen.findByText(/HEVC · NVIDIA NVENC/);
    fireEvent.click(screen.getByRole("button", { name: "Preview matches" }));
    await screen.findByText(/Preview — 2 matching/);

    fireEvent.change(screen.getByLabelText("Quality"), { target: { value: "22" } });
    expect(screen.queryByText(/Preview — 2 matching/)).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Save rule" }));
    await waitFor(() => expect(screen.getByText("Rule saved.")).toBeTruthy());
    const save = calls.find((c) => c.method === "PUT" && c.path === "/api/reencoder/rule");
    expect(save?.body.quality).toBe(22);
  });

  it("queue shows running progress and pause actions", async () => {
    enqueued = true;
    render(<Reencoder />);
    expect(await screen.findByText("Running")).toBeTruthy();
    expect(screen.getByText(/42%/)).toBeTruthy();
    expect(screen.getByText(/~30 min left/)).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Pause" }));
    await waitFor(() =>
      expect(calls.some((c) => c.path === "/api/reencoder/jobs/7/pause")).toBe(true));

    fireEvent.click(screen.getByRole("button", { name: "Pause queue" }));
    await waitFor(() => expect(screen.getByText(/Queue paused/)).toBeTruthy());
  });
});
