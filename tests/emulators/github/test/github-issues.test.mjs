import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { setTimeout as delay } from 'node:timers/promises';
import { createGitHubClient } from '../src/github-client.mjs';
import { owner, repo, token } from './emulator.mjs';

// Set by global-setup.mjs. Used only to inspect the emulator directly, bypassing Dev Proxy.
const emulatorUrl = process.env.GITHUB_EMULATOR_URL;
const devProxyLogFile = process.env.DEV_PROXY_LOG_FILE;
const github = createGitHubClient({ token });

// Must match rateLimiting.rateLimit in .devproxy/devproxyrc.json (costPerRequest is 1).
const rateLimit = 5;

describe('GitHub issues through Dev Proxy and the GitHub emulator', () => {
  it('stores issues in the emulator, not on api.github.com', async () => {
    const title = `Created through Dev Proxy ${Date.now()}`;

    const created = await github.createIssue(owner, repo, { title });
    assert.equal(created.status, 201);
    const issue = await created.json();
    assert.equal(issue.title, title);

    const listed = await github.listIssues(owner, repo);
    assert.equal(listed.status, 200);
    assert.ok((await listed.json()).some(i => i.number === issue.number), 'listed issues include the new issue');

    // The issue exists in the emulator's state, so the request that created it went to
    // the emulator. The repository doesn't exist on the real API.
    const direct = await fetch(`${emulatorUrl}/repos/${owner}/${repo}/issues/${issue.number}`, {
      headers: { authorization: `Bearer ${token}` },
    });
    assert.equal(direct.status, 200);
    assert.equal((await direct.json()).title, title);

    // The emulator sends its own X-RateLimit-* headers. Dev Proxy replaces them with the
    // simulated ones, because RateLimitingPlugin matches the original api.github.com URL.
    assert.equal(created.headers.get('x-ratelimit-limit'), String(rateLimit));
    assert.equal(listed.headers.get('x-ratelimit-remaining'), String(rateLimit - 2));
  });

  it('throttles after the simulated limit and flags retries that ignore Retry-After', async () => {
    let throttled;
    for (let i = 0; i <= rateLimit && !throttled; i++) {
      const res = await github.listIssues(owner, repo);
      if (res.status === 429) {
        throttled = res;
      } else {
        assert.equal(res.status, 200);
        await res.arrayBuffer();
      }
    }
    assert.ok(throttled, `Dev Proxy didn't throttle within ${rateLimit + 1} requests`);
    assert.ok(Number(throttled.headers.get('retry-after')) > 0, 'throttled response has Retry-After');
    await throttled.arrayBuffer();

    // Retrying without waiting for Retry-After is the client bug RetryAfterPlugin catches.
    const retry = await github.listIssues(owner, repo);
    assert.equal(retry.status, 429);
    await retry.arrayBuffer();
    // For non-Graph APIs, RetryAfterPlugin reports the violation in Dev Proxy's output.
    await waitForLog(/api\.github\.com.*before waiting for the Retry-After period/);
  });
});

async function waitForLog(pattern, timeoutMs = 5_000) {
  const deadline = Date.now() + timeoutMs;
  while (!pattern.test(await readFile(devProxyLogFile, 'utf8'))) {
    if (Date.now() > deadline) {
      assert.fail(`Dev Proxy output doesn't match ${pattern}`);
    }
    await delay(100);
  }
}
