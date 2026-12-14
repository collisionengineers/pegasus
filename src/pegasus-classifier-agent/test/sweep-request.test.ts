import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { BlobSweepMarker, handleTick, sweepDecision, type MarkerRead, type SweepMarker, type SweepMemory } from "../src/sweep-request.js";

const absent: MarkerRead = { kind: "absent" };
const present: MarkerRead = { kind: "present", etag: '"v1"' };
const slot = (time: string) => new Date(`2026-12-14T${time}Z`).getTime();
const now = (time: string) => new Date(`2026-12-14T${time}Z`);
const quiet = () => {};

class Marker implements SweepMarker {
  observed: MarkerRead = absent;
  recorded: number | undefined;
  failRead = false;
  failWrite = false;
  failRemove = false;
  calls: string[] = [];
  async read() { this.calls.push("read"); return this.observed; }
  async remove(etag: string) { this.calls.push(`delete:${etag}`); if (this.failRemove) throw new Error("delete"); }
  async readSlot() { this.calls.push("read-slot"); if (this.failRead) throw new Error("read"); return this.recorded; }
  async writeSlot(value: number) { this.calls.push("write-slot"); if (this.failWrite) throw new Error("write"); this.recorded = value; }
}

describe("classifier tick", () => {
  it("decides by the last started quarter-hour, not the minute of a tick", () => {
    const reasons = (time: string, recorded: number | undefined, memory?: number, marker: MarkerRead = absent) =>
      sweepDecision(now(time), 15, recorded, memory, marker).reasons;
    const noon = slot("12:00:00");
    const quarter = slot("12:15:00");
    assert.deepEqual(reasons("12:15:00.400", noon), ["scheduled"]);
    assert.deepEqual(reasons("12:15:31", noon), ["scheduled"]);
    assert.deepEqual(reasons("12:16:00", quarter), []);
    assert.deepEqual(reasons("12:14:59.900", noon), []);
    assert.deepEqual(reasons("12:15:00", noon), ["scheduled"]);
    assert.deepEqual(reasons("12:17:00", noon), ["scheduled"]); // request ran across 12:15
    assert.deepEqual(reasons("12:06:00", noon), []); // restart in a swept slot
    assert.deepEqual(reasons("12:06:00", undefined), ["scheduled"]);
    assert.deepEqual(reasons("12:06:00", undefined, noon), []);
    assert.deepEqual(reasons("12:06:00", noon, undefined, present), ["requested"]);
    assert.deepEqual(reasons("12:15:00", noon, undefined, present), ["scheduled", "requested"]);
    const future = new Date("2099-01-01T00:00:00Z").getTime();
    assert.deepEqual(reasons("12:15:00", future, quarter), []);
    assert.deepEqual(reasons("12:15:00", quarter, future), []);
  });

  it("writes the due slot and deletes the request before sweeping and logs both reasons", async () => {
    const marker = new Marker();
    marker.observed = present;
    marker.recorded = slot("12:00:00");
    const memory: SweepMemory = { lastScheduledSlot: undefined };
    const reports: unknown[] = [];
    await handleTick(now("12:15:31"), 15, marker, memory, async () => { marker.calls.push("sweep"); }, quiet,
      (message, properties) => { reports.push({ message, properties }); });
    assert.deepEqual(marker.calls, ["read", "read-slot", "write-slot", 'delete:"v1"', "sweep"]);
    assert.deepEqual(reports, [{ message: "classifier sweep starting", properties: { reasons: ["scheduled", "requested"] } }]);
    assert.equal(memory.lastScheduledSlot, slot("12:15:00"));
  });

  it("a request alone does not change the scheduled slot", async () => {
    const marker = new Marker(); marker.recorded = slot("12:00:00"); marker.observed = present;
    const memory: SweepMemory = { lastScheduledSlot: undefined };
    const reports: unknown[] = [];
    await handleTick(now("12:12:00"), 15, marker, memory, async () => {}, quiet, (_message, properties) => { reports.push(properties); });
    assert.deepEqual([...reports], [{ reasons: ["requested"] }]);
    assert.ok(!marker.calls.includes("write-slot"));
    assert.equal(memory.lastScheduledSlot, slot("12:00:00"));
    marker.observed = absent;
    await handleTick(now("12:17:00"), 15, marker, memory, async () => {}, quiet, (_message, properties) => { reports.push(properties); });
    assert.deepEqual(reports[1], { reasons: ["scheduled"] });
  });

  it("uses memory when storage cannot be read or written, running once per slot", async () => {
    const marker = new Marker(); marker.failRead = true; marker.failWrite = true;
    const memory: SweepMemory = { lastScheduledSlot: undefined };
    let sweeps = 0;
    const reports: unknown[] = [];
    const sweep = async () => { sweeps++; };
    const report = (_message: string, properties?: Record<string, unknown>) => { reports.push(properties); };
    await handleTick(now("12:15:00.400"), 15, marker, memory, sweep, quiet, report);
    await handleTick(now("12:16:00"), 15, marker, memory, sweep, quiet, report);
    assert.equal(sweeps, 1);
    assert.equal(memory.lastScheduledSlot, slot("12:15:00"));
    assert.deepEqual(reports, [{ reasons: ["scheduled"] }]);
    await handleTick(now("12:30:00"), 15, marker, memory, sweep, quiet, report);
    assert.equal(sweeps, 2);
  });

  it("remembers a successfully read slot if storage later fails", async () => {
    const marker = new Marker(); marker.recorded = slot("12:00:00");
    const memory: SweepMemory = { lastScheduledSlot: undefined };
    let runs = 0;
    await handleTick(now("12:06:00"), 15, marker, memory, async () => { runs++; }, quiet, quiet);
    marker.failRead = true;
    await handleTick(now("12:07:00"), 15, marker, memory, async () => { runs++; }, quiet, quiet);
    assert.equal(runs, 0);
    assert.equal(memory.lastScheduledSlot, slot("12:00:00"));
  });

  it("logs and overwrites a future recorded slot, then does not repeat", async () => {
    const marker = new Marker(); marker.recorded = new Date("2099-01-01T00:00:00Z").getTime();
    const future = marker.recorded;
    const memory: SweepMemory = { lastScheduledSlot: slot("12:00:00") };
    const errors: unknown[] = [];
    let runs = 0;
    const log = (message: string, properties?: Record<string, unknown>) => { errors.push({ message, properties }); };
    const run = async () => { runs++; };
    await handleTick(now("12:15:31"), 15, marker, memory, run, log, quiet);
    assert.equal(runs, 1);
    assert.equal(marker.recorded, slot("12:15:00"));
    assert.equal(memory.lastScheduledSlot, slot("12:15:00"));
    assert.deepEqual([...errors], [{ message: "classifier scheduled slot is in the future", properties: { recorded: future, inMemory: slot("12:00:00") } }]);
    await handleTick(now("12:16:00"), 15, marker, memory, run, log, quiet);
    assert.equal(runs, 1);
    assert.equal(errors.length, 1);
  });

  it("keeps a valid in-memory slot when a future record cannot be overwritten", async () => {
    const marker = new Marker();
    marker.recorded = new Date("2099-01-01T00:00:00Z").getTime();
    marker.failWrite = true;
    const memory: SweepMemory = { lastScheduledSlot: undefined };
    let runs = 0;
    const run = async () => { runs++; };
    await handleTick(now("12:15:00"), 15, marker, memory, run, quiet, quiet);
    await handleTick(now("12:16:00"), 15, marker, memory, run, quiet, quiet);
    await handleTick(now("12:17:00"), 15, marker, memory, run, quiet, quiet);
    assert.equal(runs, 1);
    assert.equal(memory.lastScheduledSlot, slot("12:15:00"));
    await handleTick(now("12:30:00"), 15, marker, memory, run, quiet, quiet);
    assert.equal(runs, 2);
    assert.equal(memory.lastScheduledSlot, slot("12:30:00"));
  });

  it("rejects a future in-memory slot during a storage outage, then does not repeat", async () => {
    const marker = new Marker(); marker.failRead = true; marker.failWrite = true;
    const future = new Date("2099-01-01T00:00:00Z").getTime();
    const memory: SweepMemory = { lastScheduledSlot: future };
    const errors: string[] = [];
    let runs = 0;
    const log = (message: string) => { errors.push(message); };
    const run = async () => { runs++; };
    await handleTick(now("12:15:31"), 15, marker, memory, run, log, quiet);
    assert.equal(runs, 1);
    assert.equal(memory.lastScheduledSlot, slot("12:15:00"));
    assert.equal(errors.filter(message => message === "classifier scheduled slot is in the future").length, 1);
    await handleTick(now("12:16:00"), 15, marker, memory, run, log, quiet);
    assert.equal(runs, 1);
    assert.equal(errors.filter(message => message === "classifier scheduled slot is in the future").length, 1);
  });

  it("keeps the scheduled sweep when request removal fails, but does not loop on a request alone", async () => {
    const marker = new Marker(); marker.recorded = slot("12:00:00"); marker.observed = present; marker.failRemove = true;
    const memory: SweepMemory = { lastScheduledSlot: undefined };
    let runs = 0;
    await handleTick(now("12:12:00"), 15, marker, memory, async () => { runs++; }, quiet, quiet);
    assert.equal(runs, 0);
    await handleTick(now("12:15:00"), 15, marker, memory, async () => { runs++; }, quiet, quiet);
    assert.equal(runs, 1);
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

  it("reads and writes the scheduled slot", async () => {
    const send: typeof fetch = async (input, init) => {
      assert.match(String(input), /last-scheduled-sweep$/);
      assert.ok(init);
      if (init.method === "GET") return new Response("2026-12-14T12:15:00.000Z", { status: 200 });
      assert.equal(init.method, "PUT");
      assert.equal(init.body, "2026-12-14T12:15:00.000Z");
      assert.equal((init.headers as Record<string, string>)["x-ms-blob-type"], "BlockBlob");
      return response(201);
    };
    const marker = new BlobSweepMarker("account", token, send);
    assert.equal(await marker.readSlot(), slot("12:15:00"));
    await marker.writeSlot(slot("12:15:00"));
  });

  it("treats a missing slot as absent and a broken slot as a storage error", async () => {
    const missing = new BlobSweepMarker("account", token, transport(response(404, { "x-ms-error-code": "BlobNotFound" })));
    assert.equal(await missing.readSlot(), undefined);
    const invalid = new BlobSweepMarker("account", token, transport(new Response("not a slot", { status: 200 })));
    await assert.rejects(invalid.readSlot());
  });

  it("bounds a stalled storage request", async () => {
    const send: typeof fetch = async (_input, init) => await new Promise<Response>((_resolve, reject) => {
      const backstop = setTimeout(() => reject(new Error("timeout did not fire")), 6_000);
      init?.signal?.addEventListener("abort", () => { clearTimeout(backstop); reject(new Error("timed out")); }, { once: true });
    });
    await assert.rejects(new BlobSweepMarker("account", token, send).read(), /timed out/);
  });
});
