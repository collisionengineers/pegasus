import { randomUUID } from "node:crypto";
import { ManagedIdentityCredential } from "@azure/identity";
import type { Logger } from "./tools.js";

/** Shared by the timer and HTTP functions, which run in separate Flex groups. */
export interface SweepLease {
  signal: AbortSignal;
  check(): void;
  release(): Promise<void>;
}

export interface LeaseTransport {
  acquire(id: string): Promise<boolean>;
  renew(id: string): Promise<void>;
  release(id: string): Promise<void>;
}

export async function acquireSweepLease(transport: LeaseTransport, log: Logger): Promise<SweepLease | undefined> {
  const id = randomUUID();
  const acquiredAt = performance.now();
  if (!await transport.acquire(id)) return undefined;
  const controller = new AbortController();
  let deadline = acquiredAt + 60_000;
  let stopped = false;
  let renewal: Promise<void> = Promise.resolve();
  const interval = setInterval(() => {
    if (stopped) return;
    renewal = renewal.then(async () => {
      if (stopped) return;
      if (performance.now() >= deadline) throw new Error("classifier sweep lease expired");
      const started = performance.now();
      await transport.renew(id);
      deadline = started + 60_000;
      if (performance.now() >= deadline) throw new Error("classifier sweep lease expired");
    }).catch((error: unknown) => {
      log("classifier sweep lease renewal failed", { error: String(error) });
      controller.abort();
    });
  }, 20_000);
  // Synchronous checks also catch a stalled event loop before its renewal timer runs.
  const signal = controller.signal;
  const expiry = setInterval(() => {
    if (performance.now() >= deadline) controller.abort();
  }, 1_000);
  return {
    signal,
    check() {
      if (performance.now() >= deadline) controller.abort();
      signal.throwIfAborted();
    },
    async release() {
      stopped = true;
      clearInterval(interval);
      clearInterval(expiry);
      await renewal;
      try { await transport.release(id); }
      catch (error) { log("classifier sweep lease release failed", { error: String(error) }); }
    },
  };
}

/** Blob REST keeps the existing identity and avoids a second storage SDK. */
export class BlobLeaseTransport implements LeaseTransport {
  private readonly credential = new ManagedIdentityCredential({ clientId: process.env.AZURE_CLIENT_ID });
  private readonly url: string;

  constructor(account: string) {
    this.url = `https://${account}.blob.core.windows.net/classifier-lock/sweep`;
  }

  private async request(query: string, headers: Record<string, string>): Promise<Response> {
    const token = await this.credential.getToken("https://storage.azure.com/.default");
    return await fetch(this.url + query, {
      method: "PUT",
      headers: { ...headers, authorization: `Bearer ${token.token}`, "x-ms-version": "2023-11-03", "x-ms-date": new Date().toUTCString(), "content-length": "0" },
    });
  }

  async acquire(id: string): Promise<boolean> {
    const create = await this.request("", { "x-ms-blob-type": "BlockBlob", "if-none-match": "*" });
    if (!create.ok && create.status !== 412 && create.status !== 409) throw new Error(`lock blob create: ${create.status}`);
    const result = await this.request("?comp=lease", { "x-ms-lease-action": "acquire", "x-ms-lease-duration": "60", "x-ms-proposed-lease-id": id });
    if (result.status === 409 && result.headers.get("x-ms-error-code") === "LeaseAlreadyPresent") return false;
    if (!result.ok) throw new Error(`lock lease acquire: ${result.status}`);
    return true;
  }

  async renew(id: string): Promise<void> {
    const result = await this.request("?comp=lease", { "x-ms-lease-action": "renew", "x-ms-lease-id": id });
    if (!result.ok) throw new Error(`lock lease renew: ${result.status}`);
  }

  async release(id: string): Promise<void> {
    const result = await this.request("?comp=lease", { "x-ms-lease-action": "release", "x-ms-lease-id": id });
    if (!result.ok) throw new Error(`lock lease release: ${result.status}`);
  }
}
