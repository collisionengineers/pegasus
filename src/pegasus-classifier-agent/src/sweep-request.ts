import { ManagedIdentityCredential } from "@azure/identity";
import type { Logger } from "./tools.js";

export type MarkerRead = { kind: "present"; etag: string } | { kind: "absent" } | { kind: "unavailable" };

function currentSlot(now: Date, intervalMinutes: number): number {
  const intervalMs = intervalMinutes * 60_000;
  return Math.floor(now.getTime() / intervalMs) * intervalMs;
}

/** The UTC interval containing this instant and why this tick should sweep. */
export function sweepDecision(now: Date, intervalMinutes: number, recorded: number | undefined,
  inMemory: number | undefined, marker: MarkerRead): { slot: number; scheduled: boolean; reasons: string[] } {
  const slot = currentSlot(now, intervalMinutes);
  const validRecorded = recorded !== undefined && recorded <= slot ? recorded : Number.NEGATIVE_INFINITY;
  const validMemory = inMemory !== undefined && inMemory <= slot ? inMemory : Number.NEGATIVE_INFINITY;
  const scheduled = Math.max(validRecorded, validMemory) < slot;
  const reasons: string[] = [];
  if (scheduled) reasons.push("scheduled");
  if (marker.kind === "present") reasons.push("requested");
  return { slot, scheduled, reasons };
}

export interface SweepMarker {
  read(): Promise<MarkerRead>;
  remove(etag: string): Promise<void>;
  readSlot(): Promise<number | undefined>;
  writeSlot(slot: number): Promise<void>;
}

/** In-process fallback, retained when the storage record is unavailable. */
export interface SweepMemory { lastScheduledSlot: number | undefined }

export async function handleTick(now: Date, interval: number, marker: SweepMarker, memory: SweepMemory,
  sweep: () => Promise<void>, log: Logger, report: Logger): Promise<void> {
  let observed: MarkerRead;
  try { observed = await marker.read(); }
  catch (error) { log("classifier request read failed", { error: String(error) }); observed = { kind: "unavailable" }; }
  let recorded: number | undefined;
  try { recorded = await marker.readSlot(); }
  catch (error) { log("classifier scheduled slot read failed", { error: String(error) }); }
  const slot = currentSlot(now, interval);
  if ((recorded !== undefined && recorded > slot)
      || (memory.lastScheduledSlot !== undefined && memory.lastScheduledSlot > slot)) {
    log("classifier scheduled slot is in the future", { recorded, inMemory: memory.lastScheduledSlot });
    if (recorded !== undefined && recorded > slot) recorded = undefined;
    if (memory.lastScheduledSlot !== undefined && memory.lastScheduledSlot > slot) memory.lastScheduledSlot = undefined;
  }
  if (recorded !== undefined && recorded > (memory.lastScheduledSlot ?? Number.NEGATIVE_INFINITY)) {
    memory.lastScheduledSlot = recorded;
  }
  const decision = sweepDecision(now, interval, recorded, memory.lastScheduledSlot, observed);
  if (decision.reasons.length === 0) return;
  if (decision.scheduled) {
    memory.lastScheduledSlot = decision.slot;
    try { await marker.writeSlot(decision.slot); }
    catch (error) { log("classifier scheduled slot write failed", { error: String(error) }); }
  }
  if (observed.kind === "present") {
    try { await marker.remove(observed.etag); }
    catch (error) {
      log("classifier request removal failed", { error: String(error) });
      if (!decision.scheduled) return;
    }
  }
  report("classifier sweep starting", { reasons: decision.reasons });
  await sweep();
}

const credential = new ManagedIdentityCredential({ clientId: process.env.AZURE_CLIENT_ID });

export class BlobSweepMarker implements SweepMarker {
  private readonly container: string;
  constructor(account: string,
    private readonly token: (signal: AbortSignal) => Promise<string> = async signal =>
      (await credential.getToken("https://storage.azure.com/.default", { abortSignal: signal })).token,
    private readonly send: typeof fetch = fetch) {
    this.container = account ? `https://${account}.blob.core.windows.net/classifier-requests` : "";
  }

  private async request(name: string, method: "HEAD" | "GET" | "PUT" | "DELETE", etag?: string, body?: string): Promise<Response> {
    if (!this.container) throw new Error("CLASSIFIER_STORAGE_ACCOUNT missing");
    const signal = AbortSignal.timeout(5_000);
    const token = await this.token(signal);
    return await this.send(`${this.container}/${name}`, { method, signal, ...(body !== undefined ? { body } : {}), headers: {
      authorization: `Bearer ${token}`, "x-ms-version": "2023-11-03", "x-ms-date": new Date().toUTCString(),
      ...(etag ? { "if-match": etag } : {}), ...(method === "PUT" ? { "x-ms-blob-type": "BlockBlob" } : {}),
    } });
  }

  async read(): Promise<MarkerRead> {
    const response = await this.request("sweep-requested", "HEAD");
    if (response.status === 404 && response.headers.get("x-ms-error-code") === "BlobNotFound") return { kind: "absent" };
    if (!response.ok) throw new Error(`classifier request read: ${response.status}`);
    const etag = response.headers.get("etag");
    if (!etag) throw new Error("classifier request has no ETag");
    return { kind: "present", etag };
  }

  async remove(etag: string): Promise<void> {
    const response = await this.request("sweep-requested", "DELETE", etag);
    if (!response.ok) throw new Error(`classifier request removal: ${response.status}`);
  }

  async readSlot(): Promise<number | undefined> {
    const response = await this.request("last-scheduled-sweep", "GET");
    if (response.status === 404 && response.headers.get("x-ms-error-code") === "BlobNotFound") return undefined;
    if (!response.ok) throw new Error(`classifier scheduled slot read: ${response.status}`);
    const slot = Date.parse(await response.text());
    if (!Number.isFinite(slot)) throw new Error("invalid classifier scheduled slot");
    return slot;
  }

  async writeSlot(slot: number): Promise<void> {
    const response = await this.request("last-scheduled-sweep", "PUT", undefined, new Date(slot).toISOString());
    if (!response.ok) throw new Error(`classifier scheduled slot write: ${response.status}`);
  }
}
