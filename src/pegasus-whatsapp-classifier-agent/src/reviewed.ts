// Per-message reviewed state and resumable scan cursor between bounded sweeps
// so already-reviewed messages are skipped and older cursor pages are never
// starved. Dry-run records are explicitly ignored by live write sweeps so a
// local dry run can never suppress subsequent writes.

import { createHash } from "node:crypto";
import { mkdir, readFile, rename, writeFile } from "node:fs/promises";
import { dirname } from "node:path";
import type { WhatsAppWindowMessage } from "./contract.js";

export interface ScanCursor {
  beforeUtc: string;
  beforeId: string;
}

export interface ReviewedRecord {
  fingerprint: string;
  outcome: "reviewed" | "retrying" | "failed";
  attempts: number;
  /** Live write records close messages; dry_run records never suppress live writes. */
  mode?: "live" | "dry_run";
}

export interface ReviewedStore {
  get(messageId: string): Promise<ReviewedRecord | undefined>;
  set(messageId: string, record: ReviewedRecord): Promise<void>;
  getCursor?(): Promise<ScanCursor | null>;
  setCursor?(cursor: ScanCursor | null): Promise<void>;
}

/** Fingerprint of a message's live state; any change re-opens it for review. */
export function messageFingerprint(
  msg: Pick<
    WhatsAppWindowMessage,
    "messageId" | "version" | "triageDisposition" | "linkedCaseIds" | "endedCaseIds" | "revoked"
  >,
): string {
  const payload = JSON.stringify({
    id: msg.messageId.toLowerCase(),
    v: msg.version ?? 1,
    d: msg.triageDisposition,
    l: [...msg.linkedCaseIds].sort(),
    e: [...msg.endedCaseIds].sort(),
    r: msg.revoked,
  });
  return createHash("sha256").update(payload).digest("hex").slice(0, 24);
}

export function reviewedAt(fingerprint: string): ReviewedRecord {
  return { fingerprint, outcome: "reviewed", attempts: 0, mode: "live" };
}

/**
 * Whether a message is closed at its current fingerprint for live sweeps.
 * Dry-run records (mode === "dry_run") NEVER close a message or suppress writes.
 */
export function isClosedAt(record: ReviewedRecord | undefined, fingerprint: string): boolean {
  return record !== undefined
    && record.mode !== "dry_run"
    && record.fingerprint === fingerprint
    && (record.outcome === "reviewed" || record.outcome === "failed");
}

export function attemptsAt(record: ReviewedRecord | undefined, fingerprint: string): number {
  return record !== undefined
    && record.mode !== "dry_run"
    && record.fingerprint === fingerprint
    ? record.attempts
    : 0;
}

interface ReviewedFile {
  whatsapp: Record<string, ReviewedRecord>;
  cursor?: ScanCursor | null;
}

function parseCursor(raw: unknown): ScanCursor | null {
  if (typeof raw !== "object" || raw === null) {
    return null;
  }
  const obj = raw as Record<string, unknown>;
  if (typeof obj.beforeUtc === "string" && obj.beforeUtc.length > 0 && typeof obj.beforeId === "string" && obj.beforeId.length > 0) {
    return { beforeUtc: obj.beforeUtc, beforeId: obj.beforeId };
  }
  return null;
}

export class FileReviewedStore implements ReviewedStore {
  constructor(private readonly path: string) {}

  private async load(): Promise<ReviewedFile> {
    try {
      const parsed = JSON.parse(await readFile(this.path, "utf8")) as Partial<ReviewedFile>;
      return {
        whatsapp: parsed.whatsapp ?? {},
        cursor: parseCursor(parsed.cursor),
      };
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === "ENOENT") {
        return { whatsapp: {}, cursor: null };
      }
      throw error;
    }
  }

  private async save(file: ReviewedFile): Promise<void> {
    await mkdir(dirname(this.path), { recursive: true });
    const temporary = `${this.path}.tmp`;
    await writeFile(temporary, `${JSON.stringify(file, null, 2)}\n`, "utf8");
    await rename(temporary, this.path);
  }

  async get(messageId: string): Promise<ReviewedRecord | undefined> {
    return (await this.load()).whatsapp[messageId.toLowerCase()];
  }

  async set(messageId: string, record: ReviewedRecord): Promise<void> {
    const file = await this.load();
    file.whatsapp[messageId.toLowerCase()] = {
      fingerprint: record.fingerprint,
      outcome: record.outcome,
      attempts: record.attempts,
      mode: record.mode ?? "live",
    };
    await this.save(file);
  }

  async getCursor(): Promise<ScanCursor | null> {
    return (await this.load()).cursor ?? null;
  }

  async setCursor(cursor: ScanCursor | null): Promise<void> {
    const file = await this.load();
    file.cursor = cursor ? { beforeUtc: cursor.beforeUtc, beforeId: cursor.beforeId } : null;
    await this.save(file);
  }
}

export class MemoryReviewedStore implements ReviewedStore {
  private readonly entries = new Map<string, ReviewedRecord>();
  private cursor: ScanCursor | null = null;

  async get(messageId: string): Promise<ReviewedRecord | undefined> {
    return this.entries.get(messageId.toLowerCase());
  }

  async set(messageId: string, record: ReviewedRecord): Promise<void> {
    this.entries.set(messageId.toLowerCase(), { ...record, mode: record.mode ?? "live" });
  }

  async getCursor(): Promise<ScanCursor | null> {
    return this.cursor ? { ...this.cursor } : null;
  }

  async setCursor(cursor: ScanCursor | null): Promise<void> {
    this.cursor = cursor ? { beforeUtc: cursor.beforeUtc, beforeId: cursor.beforeId } : null;
  }
}
