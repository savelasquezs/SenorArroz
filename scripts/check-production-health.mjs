import { setTimeout as delay } from 'node:timers/promises';
import { pathToFileURL } from 'node:url';

export async function checkHealth(url, {
  samples = 5, timeoutMs = 5000, intervalMs = 2000, failureThreshold = 2,
  emit = console.log,
} = {}) {
  const target = new URL(url);
  if (!['http:', 'https:'].includes(target.protocol) || target.username || target.password || target.search) {
    throw new Error('Use an HTTP(S) health endpoint without credentials or query parameters.');
  }
  const results = [];
  for (let index = 0; index < samples; index++) {
    const started = performance.now();
    let result;
    try {
      const response = await fetch(target, {
        signal: AbortSignal.timeout(timeoutMs), redirect: 'manual',
        headers: { 'User-Agent': 'SenorArroz-External-Health/1.0', 'Cache-Control': 'no-cache' },
      });
      result = {
        ok: response.status >= 200 && response.status < 300,
        status: response.status,
        requestId: response.headers.get('x-railway-request-id'),
      };
      await response.body?.cancel();
    } catch (error) {
      // Do not log response bodies, tokens, connection strings or arbitrary error messages.
      result = { ok: false, status: null, error: error.name };
    }
    result.timestamp = new Date().toISOString();
    result.durationMs = Math.round(performance.now() - started);
    results.push(result);
    emit(JSON.stringify({ sample: index + 1, ...result }));
    if (index + 1 < samples) await delay(intervalMs);
  }
  const failures = results.filter(result => !result.ok).length;
  const healthy = failures < failureThreshold;
  emit(JSON.stringify({ healthy, samples, failures, failureThreshold }));
  return { healthy, results };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    const result = await checkHealth(process.argv[2] ?? 'https://senorarrozapi.up.railway.app/health/ready');
    process.exitCode = result.healthy ? 0 : 1;
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
