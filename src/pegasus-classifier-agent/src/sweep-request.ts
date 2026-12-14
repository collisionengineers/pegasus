import { ManagedIdentityCredential } from "@azure/identity";
import type { Logger } from "./tools.js";

export type MarkerRead = { kind: "present"; etag: string } | { kind: "absent" } | { kind: "unavailable" };

/** Use the nearest minute when the timer does not supply a reliable occurrence. */
export function roundedMinute(now: Date): Date {
  return new Date(Math.round(now.getTime() / 60_000) * 60_000);
}

export function sweepReasons(occurrence: Date, isPastDue: boolean, intervalMinutes: number, marker: MarkerRead): string[] {
  const reasons: string[] = [];
  if (occurrence.getUTCMinutes() % intervalMinutes === 0) reasons.push("scheduled");
  if (isPastDue) reasons.push("past due");
  if (marker.kind === "present") reasons.push("requested");
  return reasons;
}

export interface SweepMarker {
  read(): Promise<MarkerRead>;
  remove(etag: string): Promise<void>;
}

export async function handleTick(occurrence: Date, isPastDue: boolean, interval: number, marker: SweepMarker, sweep: () => Promise<void>, log: Logger, report: Logger): Promise<void> {
  let observed: MarkerRead;
  try { observed = await marker.read(); }
  catch (error) { log("classifier request read failed", { error: String(error) }); observed = { kind: "unavailable" }; }
  const scheduled = sweepReasons(occurrence, isPastDue, interval, { kind: "absent" }).length > 0;
  const reasons = sweepReasons(occurrence, isPastDue, interval, observed);
  if (reasons.length === 0) return;
  if (observed.kind === "present") {
    try { await marker.remove(observed.etag); }
    catch (error) {
      log("classifier request removal failed", { error: String(error) });
      if (!scheduled) return;
    }
  }
  report("classifier sweep starting", { reasons });
  await sweep();
}

const credential = new ManagedIdentityCredential({ clientId: process.env.AZURE_CLIENT_ID });

export class BlobSweepMarker implements SweepMarker {
  private readonly url: string;
  constructor(account: string,
    private readonly token: (signal: AbortSignal) => Promise<string> = async signal =>
      (await credential.getToken("https://storage.azure.com/.default", { abortSignal: signal })).token,
    private readonly send: typeof fetch = fetch) {
    this.url = account ? `https://${account}.blob.core.windows.net/classifier-requests/sweep-requested` : "";
  }

  private async request(method: "HEAD" | "DELETE", etag?: string): Promise<Response> {
    if (!this.url) throw new Error("CLASSIFIER_STORAGE_ACCOUNT missing");
    const signal = AbortSignal.timeout(5_000);
    const token = await this.token(signal);
    return await this.send(this.url, { method, signal, headers: {
      authorization: `Bearer ${token}`, "x-ms-version": "2023-11-03", "x-ms-date": new Date().toUTCString(),
      ...(etag ? { "if-match": etag } : {}),
    } });
  }

  async read(): Promise<MarkerRead> {
    const response = await this.request("HEAD");
    if (response.status === 404 && response.headers.get("x-ms-error-code") === "BlobNotFound") return { kind: "absent" };
    if (!response.ok) throw new Error(`classifier request read: ${response.status}`);
    const etag = response.headers.get("etag");
    if (!etag) throw new Error("classifier request has no ETag");
    return { kind: "present", etag };
  }

  async remove(etag: string): Promise<void> {
    const response = await this.request("DELETE", etag);
    if (!response.ok) throw new Error(`classifier request removal: ${response.status}`);
  }
}
