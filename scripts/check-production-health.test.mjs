import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { test } from 'node:test';
import { checkHealth } from './check-production-health.mjs';

async function sample(t, statuses, options = {}) {
  let requests = 0;
  const server = createServer((request, response) => {
    const status = statuses[requests++ % statuses.length];
    if (status === 'stall') return;
    response.writeHead(status, { 'x-railway-request-id': 'test-request' });
    response.end();
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => { server.closeAllConnections(); server.close(); });
  const result = await checkHealth(`http://127.0.0.1:${server.address().port}/health/ready`, {
    samples: 5, timeoutMs: 2000, intervalMs: 0, emit: () => {}, ...options,
  });
  assert.equal(requests, 5);
  return result;
}

test('a recovered response does not conceal repeated intermittent 502s', async t => {
  const result = await sample(t, [200, 502, 200, 502, 200]);
  assert.equal(result.healthy, false);
  assert.equal(result.results.filter(row => !row.ok).length, 2);
  assert.equal(result.results[1].requestId, 'test-request');
});

test('an isolated transient failure is retained without declaring an incident', async t => {
  const result = await sample(t, [200, 502, 200, 200, 200]);
  assert.equal(result.healthy, true);
  assert.equal(result.results[1].status, 502);
});

test('timeouts are bounded and count toward failure', async t => {
  const result = await sample(t, ['stall'], { timeoutMs: 100 });
  assert.equal(result.healthy, false);
  assert.ok(result.results.every(row => row.error === 'TimeoutError'));
});

test('redirects are failures rather than false successful health checks', async t => {
  assert.equal((await sample(t, [302])).healthy, false);
});

test('successful 2xx responses pass', async t => {
  assert.equal((await sample(t, [200, 204])).healthy, true);
});
