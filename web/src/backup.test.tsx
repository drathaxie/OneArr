import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { Settings } from "./pages";
import { setToken } from "./api";

// Settings > Backup & Restore: honest secrets copy, create (plain and passphrase),
// schedule save, and the preview -> confirm restore flow. Fetch is mocked; FormData
// uploads are captured as-is so the preview request shape is exercised for real.

interface Call {
  method: string;
  path: string;
  body?: unknown;
  form?: FormData;
}

let calls: Call[];
let pendingRestore: boolean;

const backupsData = () => ({
  schedule: {
    enabled: true, intervalHours: 24, retention: 7, folder: "/config/backups",
    lastSuccessUtc: "2026-12-13T12:00:00Z", lastError: null, nextDueUtc: "2026-12-14T12:00:00Z",
  },
  backups: [
    {
      name: "onearr-backup-20261213-120000.zip", sizeBytes: 2048,
      createdUtc: "2026-12-13T12:00:00Z", secretsMode: "excluded",
      appVersion: "0.3.0", schemaMigration: "20261127054704_AddNotifiedStatus",
    },
    {
      name: "onearr-backup-20261212-120000-encrypted.onearrbackup", sizeBytes: 4096,
      createdUtc: "2026-12-12T12:00:00Z", secretsMode: "encrypted",
      appVersion: "0.3.0", schemaMigration: null,
    },
  ],
  pendingRestore,
});

function fakeFetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const path = String(input);
  const method = init?.method ?? "GET";
  const isForm = typeof FormData !== "undefined" && init?.body instanceof FormData;
  calls.push({
    method, path,
    body: init?.body && !isForm ? JSON.parse(String(init.body)) : undefined,
    form: isForm ? (init.body as FormData) : undefined,
  });
  const key = `${method} ${path}`;
  const routes: Record<string, { status?: number; body?: unknown }> = {
    "GET /api/backups": { body: backupsData() },
    "POST /api/backups": {
      status: 201,
      body: {
        name: "onearr-backup-20261213-130000.zip", sizeBytes: 2048,
        createdUtc: "2026-12-13T13:00:00Z", secretsMode: "excluded",
        appVersion: "0.3.0", schemaMigration: "20261127054704_AddNotifiedStatus",
      },
    },
    "PUT /api/backups/schedule": { body: backupsData().schedule },
    "POST /api/backups/restore/preview": {
      body: {
        stagingId: "abc123", secretsMode: "excluded", appVersion: "0.3.0",
        createdUtc: "2026-12-13T12:00:00Z", schemaMigration: "20261127054704_AddNotifiedStatus",
        archive: { mediaItems: 10, qualityProfiles: 2, libraryRoots: 2, settingsKeys: 12, indexers: 1, downloadClients: 1 },
        current: { mediaItems: 3, qualityProfiles: 2, libraryRoots: 1, settingsKeys: 9, indexers: 1, downloadClients: 1 },
        warnings: ["Secrets are not in this backup.", "Automatic grabbing is switched off by the restore."],
      },
    },
    "POST /api/backups/restore/apply": {
      body: { message: "Restore staged. Restart OneArr to finish.", restartRequired: true },
    },
    "DELETE /api/backups/restore/pending": { status: 204 },
  };
  const route = routes[key] ?? { status: 404, body: { error: `unexpected ${key}` } };
  return Promise.resolve(new Response(route.status === 204 ? null : JSON.stringify(route.body ?? null), {
    status: route.status ?? 200,
    headers: { "Content-Type": "application/json" },
  }));
}

beforeEach(() => {
  calls = [];
  pendingRestore = false;
  localStorage.clear();
  setToken("test-session-token");
  vi.stubGlobal("fetch", fakeFetch);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  setToken(null);
});

describe("backup & restore settings", () => {
  it("states the secrets design plainly and lists existing backups", async () => {
    render(<Settings initialSection="backup" />);
    await screen.findByRole("heading", { name: "Backup & Restore" });
    expect(screen.getByText(/By default, secrets are excluded/)).toBeTruthy();
    expect(screen.getByText(/Scheduled backups always exclude secrets/)).toBeTruthy();
    expect(await screen.findByText("onearr-backup-20261213-120000.zip")).toBeTruthy();
    expect(screen.getByText("Secrets excluded")).toBeTruthy();
    expect(screen.getByText("Encrypted (includes secrets)")).toBeTruthy();
    expect(screen.getByText(/Last successful backup:/)).toBeTruthy();
  });

  it("creates a secrets-excluded backup by default", async () => {
    render(<Settings initialSection="backup" />);
    fireEvent.click(await screen.findByRole("button", { name: "Back up now" }));
    await screen.findByText(/created \(.*secrets excluded\)/);
    const post = calls.find((c) => c.method === "POST" && c.path === "/api/backups");
    expect(post?.body).toEqual({ passphrase: null });
  });

  it("requires a matching 12+ character passphrase for an encrypted backup", async () => {
    render(<Settings initialSection="backup" />);
    fireEvent.click(await screen.findByLabelText(/Include secrets, encrypted with a passphrase/));
    const button = screen.getByRole("button", { name: "Back up now" }) as HTMLButtonElement;
    expect(button.disabled).toBe(true);
    fireEvent.change(screen.getByLabelText("Backup passphrase"), { target: { value: "correct horse battery" } });
    fireEvent.change(screen.getByLabelText("Repeat passphrase"), { target: { value: "correct horse batter" } });
    expect(button.disabled).toBe(true);
    fireEvent.change(screen.getByLabelText("Repeat passphrase"), { target: { value: "correct horse battery" } });
    expect(button.disabled).toBe(false);
    fireEvent.click(button);
    await waitFor(() => expect(calls.some((c) => c.method === "POST" && c.path === "/api/backups")).toBe(true));
    const post = calls.find((c) => c.method === "POST" && c.path === "/api/backups");
    expect(post?.body).toEqual({ passphrase: "correct horse battery" });
  });

  it("saves the schedule", async () => {
    render(<Settings initialSection="backup" />);
    const retention = await screen.findByLabelText("Backups to keep");
    fireEvent.change(retention, { target: { value: "14" } });
    fireEvent.click(screen.getByRole("button", { name: "Save schedule" }));
    await screen.findByText("Backup schedule saved.");
    const put = calls.find((c) => c.method === "PUT" && c.path === "/api/backups/schedule");
    expect(put?.body).toMatchObject({ enabled: true, intervalHours: 24, retention: 14, folder: "/config/backups" });
  });

  it("previews counts and warnings before confirming a restore", async () => {
    render(<Settings initialSection="backup" />);
    const select = await screen.findByLabelText("Existing backup");
    fireEvent.change(select, { target: { value: "onearr-backup-20261213-120000.zip" } });
    fireEvent.click(screen.getByRole("button", { name: "Preview restore" }));
    await screen.findByRole("heading", { name: "Restore preview" });
    expect(screen.getByText("Media items")).toBeTruthy();
    expect(screen.getByText("Secrets are not in this backup.")).toBeTruthy();
    const preview = calls.find((c) => c.path === "/api/backups/restore/preview");
    expect(preview?.form?.get("name")).toBe("onearr-backup-20261213-120000.zip");
    // Nothing applied yet: confirm is a separate, explicit step.
    expect(calls.some((c) => c.path === "/api/backups/restore/apply")).toBe(false);
    fireEvent.click(screen.getByRole("button", { name: "Confirm restore" }));
    await screen.findByText(/Restore staged\. Restart OneArr to finish\./);
    const apply = calls.find((c) => c.path === "/api/backups/restore/apply");
    expect(apply?.body).toEqual({ stagingId: "abc123", confirmed: true });
  });

  it("shows a staged restore banner with a cancel option", async () => {
    pendingRestore = true;
    render(<Settings initialSection="backup" />);
    await screen.findByRole("heading", { name: "Restore staged — restart required" });
    fireEvent.click(screen.getByRole("button", { name: "Cancel staged restore" }));
    await screen.findByText(/Staged restore cancelled/);
    expect(calls.some((c) => c.method === "DELETE" && c.path === "/api/backups/restore/pending")).toBe(true);
  });
});
