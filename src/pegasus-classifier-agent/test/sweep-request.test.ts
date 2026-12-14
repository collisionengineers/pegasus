import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { BlobSweepMarker, handleTick, roundedMinute, sweepReasons, type MarkerRead, type SweepMarker } from "../src/sweep-request.js";

const absent: MarkerRead = { kind: "absent" };
const present: MarkerRead = { kind: "present", etag: '"v1"' };
const unavailable: MarkerRead = { kind: "unavailable" };
const quarter = new Date("2026-12-14T12:15:00Z");
const other = new Date("2026-12-14T12:16:00Z");
const quiet = () => {};

describe("classifier tick", () => {
  it("uses the rounded occurrence, past-due flag and request", () => {
    const reasons = (time: string, pastDue = false, marker: MarkerRead = absent) =>
      sweepReasons(roundedMinute(new Date(time)), pastDue, 15, marker);
    assert.deepEqual(reasons("2026-12-14T12:14:59.900Z"), ["scheduled"]);
    assert.deepEqual(reasons("2026-12-14T12:15:00.400Z"), ["scheduled"]);
    assert.deepEqual(reasons("2026-12-14T12:15:59Z"), []);
    assert.deepEqual(reasons("2026-12-14T12:07:00Z", true), ["past due"]);
    assert.deepEqual(reasons("2026-12-14T12:18:00Z", true), ["past due"]); // requested sweep ran across 12:15
    assert.deepEqual(reasons("2026-12-14T12:16:00Z", false, present), ["requested"]);
    assert.deepEqual(reasons("2026-12-14T12:15:00Z", false, present), ["scheduled", "requested"]);
    assert.deepEqual(reasons("2026-12-14T12:16:00Z", false, unavailable), []);
  });

  it("removes the observed marker before sweeping, including on a scheduled minute", async () => {
    const calls: string[] = [];
    const marker: SweepMarker = {
      async read() { calls.push("read"); return present; },
      async remove(etag) { assert.equal(etag, '"v1"'); calls.push("delete"); },
    };
    await handleTick(quarter, false, 15, marker, async () => { calls.push("sweep"); }, quiet, quiet);
    assert.deepEqual(calls, ["read", "delete", "sweep"]);
  });

  it("keeps scheduled sweeps when storage fails, but does not claim a request was consumed", async () => {
    const marker: SweepMarker = { async read() { throw new Error("unavailable"); }, async remove() { assert.fail(); } };
    let runs = 0;
    await handleTick(quarter, false, 15, marker, async () => { runs++; }, quiet, quiet);
    await handleTick(other, false, 15, marker, async () => { runs++; }, quiet, quiet);
    assert.equal(runs, 1);
    const deletionFailure: SweepMarker = { async read() { return present; }, async remove() { throw new Error("unavailable"); } };
    await handleTick(other, false, 15, deletionFailure, async () => { runs++; }, quiet, quiet);
    assert.equal(runs, 1);
    await handleTick(quarter, false, 15, deletionFailure, async () => { runs++; }, quiet, quiet);
    assert.equal(runs, 2);
  });
});

describe("marker blob requests", () => {
  const token = async () => "test-token";
  const response = (status: number, headers: Record<string, string> = {}) => new Response(null, { status, headers });
  const transport = (result: Response): typeof fetch => async () => result;

  it("distinguishes missing blobs from storage failures and requires an ETag", async () => {
    assert.deepEqual(await new BlobSweepMarker("account", token, transport(response(404, { "x-ms-error-code": "BlobNotFound" }))).read(), absent);
    for (const result of [response(404, { "x-ms-error-code": "ContainerNotFound" }), response(403), response(200)]) {
      await assert.rejects(new BlobSweepMarker("account", token, transport(result)).read());
    }
  });

  it("deletes with the ETag returned by a read", async () => {
    const calls: { method: string | undefined; match: string | undefined }[] = [];
    const send: typeof fetch = async (_input, init) => {
      calls.push({ method: init?.method, match: (init?.headers as Record<string, string>)["if-match"] });
      return init?.method === "HEAD" ? response(200, { etag: '"v1"' }) : response(202);
    };
    const marker = new BlobSweepMarker("account", token, send);
    const read = await marker.read();
    assert.equal(read.kind, "present");
    if (read.kind === "present") await marker.remove(read.etag);
    assert.deepEqual(calls, [{ method: "HEAD", match: undefined }, { method: "DELETE", match: '"v1"' }]);
  });

  it("bounds a stalled storage request", async () => {
    const send: typeof fetch = async (_input, init) => await new Promise<Response>((_resolve, reject) => {
      const backstop = setTimeout(() => reject(new Error("timeout did not fire")), 6_000);
      init?.signal?.addEventListener("abort", () => { clearTimeout(backstop); reject(new Error("timed out")); }, { once: true });
    });
    await assert.rejects(new BlobSweepMarker("account", token, send).read(), /timed out/);
  });
});
