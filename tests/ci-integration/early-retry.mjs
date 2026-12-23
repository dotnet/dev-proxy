import assert from 'node:assert/strict';

const request = () => fetch('https://api.devproxy-ci.invalid/retry', {
  signal: AbortSignal.timeout(10_000),
});

const first = await request();
assert.equal(first.status, 429);
assert.ok(Number(first.headers.get('retry-after')) > 0);
await first.text();

// The child succeeds; the proxy must return its own nonzero verdict.
const earlyRetry = await request();
assert.equal(earlyRetry.status, 429);
await earlyRetry.text();
