import assert from "node:assert/strict";
import { describe, it, mock } from "node:test";
import { acquireSweepLease, type LeaseTransport } from "../src/sweep-lock.js";

const quiet = () => {};

describe("classifier sweep lease", () => {
  it("refuses a second sweep and releases the held lease", async () => {
    let holder: string | undefined;
    const transport: LeaseTransport = {
      async acquire(id) { if (holder) return false; holder = id; return true; },
      async renew(id) { assert.equal(id, holder); },
      async release(id) { assert.equal(id, holder); holder = undefined; },
    };
    const first = await acquireSweepLease(transport, quiet);
    assert.ok(first);
    assert.equal(await acquireSweepLease(transport, quiet), undefined);
    first.check();
    await first.release();
    const next = await acquireSweepLease(transport, quiet);
    assert.ok(next);
    await next.release();
  });

  it("aborts after renewal fails", async () => {
    mock.timers.enable({ apis: ["setInterval"] });
    try {
      const transport: LeaseTransport = {
        async acquire() { return true; },
        async renew() { throw new Error("lost"); },
        async release() {},
      };
      const lease = await acquireSweepLease(transport, quiet);
      assert.ok(lease);
      mock.timers.tick(20_000);
      await new Promise<void>((resolve) => setImmediate(resolve));
      assert.equal(lease.signal.aborted, true);
      assert.throws(() => lease.check());
      await lease.release();
    } finally { mock.timers.reset(); }
  });
});
