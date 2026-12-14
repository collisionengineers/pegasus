import { ManagedIdentityCredential } from "@azure/identity";
import type { Logger } from "./tools.js";

export type MarkerRead = { kind: "present"; etag: string } | { kind: "absent" } | { kind: "unavailable" };

/** Quarter-hour cadence is UTC, as the original Functions cron was. */
export function shouldSweep(now: Date, intervalMinutes: number, marker: MarkerRead): boolean {
  return now.getUTCMinutes() % intervalMinutes === 0 || marker.kind === "present";
}

export interface SweepMarker {
  read(): Promise<MarkerRead>;
  remove(etag: string): Promise<void>;
}

export async function handleTick(now: Date, interval: number, marker: SweepMarker, sweep: () => Promise<void>, log: Logger): Promise<void> {
  let observed: MarkerRead;
  try { observed = await marker.read(); }
  catch (error) { log("classifier request read failed", { error: String(error) }); observed = { kind: "unavailable" }; }
  const scheduled = shouldSweep(now, interval, { kind: "absent" });
  if (!shouldSweep(now, interval, observed)) return;
  if (observed.kind === "present") {
    try { await marker.remove(observed.etag); }
    catch (error) {
      log("classifier request removal failed", { error: String(error) });
      if (!scheduled) return;
    }
  }
  await sweep();
}

export class BlobSweepMarker implements SweepMarker {
  private readonly credential = new ManagedIdentityCredential({ clientId: process.env.AZURE_CLIENT_ID });
  private readonly url: string;
  constructor(account: string) { this.url = `https://${account}.blob.core.windows.net/classifier-requests/sweep-requested`; }

  private async request(method: "HEAD" | "DELETE", etag?: string): Promise<Response> {
    const signal = AbortSignal.timeout(5_000);
    const token = await this.credential.getToken("https://storage.azure.com/.default", { abortSignal: signal });
    return await fetch(this.url, { method, signal, headers: {
      authorization: `Bearer ${token.token}`, "x-ms-version": "2023-11-03", "x-ms-date": new Date().toUTCString(),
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
