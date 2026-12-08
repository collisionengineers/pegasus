// Per-message reviewed state between bounded sweeps so unproductive or already
// reviewed messages are skipped and later cursor pages are never starved.
// Mirrors src/pegasus-classifier-agent/src/reviewed.ts without touching it.

import { createHash } from "node:crypto";
import { mkdir, readFile, rename, writeFile } from "node:fs/promises";
import { dirname } from "node:path";
import type { WhatsAppWindowMessage } from "./contract.js";

export interface ReviewedRecord {
  fingerprint: string;
  outcome: "reviewed" | "retrying" | "failed";
  attempts: number;
}

export interface ReviewedStore {
  get(messageId: string): Promise<ReviewedRecord | undefined>;
  set(messageId: string, record: ReviewedRecord): Promise<void>;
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
  return { fingerprint, outcome: "reviewed", attempts: 0 };
}

export function isClosedAt(record: ReviewedRecord | undefined, fingerprint: string): boolean {
  return record !== undefined
    && record.fingerprint === fingerprint
    && (record.outcome === "reviewed" || record.outcome === "failed");
}

export function attemptsAt(record: ReviewedRecord | undefined, fingerprint: string): number {
  return record !== undefined && record.fingerprint === fingerprint ? record.attempts : 0;
}

interface ReviewedFile {
  whatsapp: Record<string, ReviewedRecord>;
}

export class FileReviewedStore implements ReviewedStore {
  constructor(private readonly path: string) {}

  private async load(): Promise<ReviewedFile> {
    try {
      const parsed = JSON.parse(await readFile(this.path, "utf8")) as Partial<ReviewedFile>;
      return { whatsapp: parsed.whatsapp ?? {} };
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === "ENOENT") {
        return { whatsapp: {} };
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
    };
    await this.save(file);
  }
}

export class MemoryReviewedStore implements ReviewedStore {
  private readonly entries = new Map<string, ReviewedRecord>();

  async get(messageId: string): Promise<ReviewedRecord | undefined> {
    return this.entries.get(messageId.toLowerCase());
  }

  async set(messageId: string, record: ReviewedRecord): Promise<void> {
    this.entries.set(messageId.toLowerCase(), { ...record });
  }
}
