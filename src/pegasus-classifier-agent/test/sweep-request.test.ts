import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { handleTick, shouldSweep, type MarkerRead, type SweepMarker } from "../src/sweep-request.js";

const absent: MarkerRead = { kind: "absent" };
const present: MarkerRead = { kind: "present", etag: '"v1"' };
const unavailable: MarkerRead = { kind: "unavailable" };
const quarter = new Date("2026-12-14T12:15:00Z");
const other = new Date("2026-12-14T12:16:00Z");
const quiet = () => {};

describe("classifier tick", () => {
  it("runs on scheduled minutes, on request, or both, including a failed storage read", () => {
    assert.equal(shouldSweep(quarter, 15, absent), true);
    assert.equal(shouldSweep(other, 15, present), true);
    assert.equal(shouldSweep(quarter, 15, present), true);
    assert.equal(shouldSweep(other, 15, absent), false);
    assert.equal(shouldSweep(other, 15, unavailable), false);
    assert.equal(shouldSweep(quarter, 15, unavailable), true);
  });

  it("removes the observed marker before sweeping", async () => {
    const calls: string[] = [];
    const marker: SweepMarker = {
      async read() { calls.push("read"); return present; },
      async remove(etag) { assert.equal(etag, '"v1"'); calls.push("delete"); },
    };
    await handleTick(other, 15, marker, async () => { calls.push("sweep"); }, quiet);
    assert.deepEqual(calls, ["read", "delete", "sweep"]);
  });

  it("keeps scheduled sweeps when storage fails, but does not claim a request was consumed", async () => {
    const marker: SweepMarker = { async read() { throw new Error("unavailable"); }, async remove() { assert.fail(); } };
    let runs = 0;
    await handleTick(quarter, 15, marker, async () => { runs++; }, quiet);
    await handleTick(other, 15, marker, async () => { runs++; }, quiet);
    assert.equal(runs, 1);
    const deletionFailure: SweepMarker = { async read() { return present; }, async remove() { throw new Error("unavailable"); } };
    await handleTick(other, 15, deletionFailure, async () => { runs++; }, quiet);
    assert.equal(runs, 1);
    await handleTick(quarter, 15, deletionFailure, async () => { runs++; }, quiet);
    assert.equal(runs, 2);
  });
});
