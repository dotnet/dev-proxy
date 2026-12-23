import assert from 'node:assert/strict';
import test from 'node:test';

test('the integration user has the reader role', async () => {
  const live = process.env.INTEGRATION_MODE === 'live';
  const baseUrl = live ? process.env.INTEGRATION_API_URL : 'https://api.devproxy-ci.invalid';
  const token = live ? process.env.INTEGRATION_API_TOKEN : undefined;
  assert.ok(!live || (baseUrl && token), 'Live tests require INTEGRATION_API_URL and INTEGRATION_API_TOKEN');

  const url = new URL('/v1/profile', baseUrl);
  assert.equal(url.protocol, 'https:', 'The integration API must use HTTPS');
  const response = await fetch(url, {
    headers: token ? { Authorization: `Bearer ${token}` } : {},
    redirect: 'error',
    signal: AbortSignal.timeout(10_000),
  });
  assert.equal(response.status, 200);
  const { id, role } = await response.json();
  assert.equal(id, 'ci-fixture');
  assert.equal(role, 'reader');
});
