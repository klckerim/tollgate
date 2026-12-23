// Gateway overhead (SPEC §6): the same request at the same rate, first straight to MockProvider (baseline), then
// through the gateway with the `mock` alias. Overhead = p95(gateway) - p95(direct); both include the same Docker
// network hop, which the subtraction removes. A warm-up phase sends both requests first (JIT, connection pools, tenant
// cache) and is left out of every figure. Run through run-overhead.sh.
import http from 'k6/http';
import { check } from 'k6';

const rate = Number(__ENV.RATE || 50);
const duration = __ENV.DURATION || '60s';
const warmupDuration = __ENV.WARMUP || '15s';
const gatewayUrl = required('GATEWAY_URL');
const mockUrl = required('MOCK_URL');
const key = required('WEIR_KEY');
const overheadBudgetMs = 30;

const body = JSON.stringify({
  model: 'mock',
  messages: [{ role: 'user', content: 'Say hello in one short sentence.' }],
  max_tokens: 32,
});

function scenario(exec, startTime) {
  return {
    executor: 'constant-arrival-rate',
    exec,
    rate,
    timeUnit: '1s',
    duration,
    startTime,
    preAllocatedVUs: Math.max(10, rate),
    maxVUs: rate * 4,
  };
}

export const options = {
  discardResponseBodies: true,
  summaryTrendStats: ['avg', 'min', 'med', 'p(90)', 'p(95)', 'p(99)', 'max'],
  scenarios: {
    // Same rate, both paths, nothing measured: the first requests after start pay for JIT and pool ramp-up.
    warmup: { ...scenario('warmup', '0s'), duration: warmupDuration },
    // A short gap after each phase so no two phases overlap.
    direct: scenario('direct', `${seconds(warmupDuration) + 5}s`),
    gateway: scenario('gateway', `${seconds(warmupDuration) + seconds(duration) + 10}s`),
  },
  thresholds: {
    // Every request must succeed: a 429 or 5xx would measure the wrong path. The warm-up is checked too: a failing
    // warm-up means the setup is wrong (key, limits, mode), and the run should say so.
    'checks{scenario:warmup}': ['rate==1'],
    'checks{scenario:direct}': ['rate==1'],
    'checks{scenario:gateway}': ['rate==1'],
    // k6 couldn't keep the rate (VU cap, slow target): the run measured less load than it claims. Not checked for the
    // warm-up, where a cold gateway may fall behind.
    'dropped_iterations{scenario:direct}': ['count==0'],
    'dropped_iterations{scenario:gateway}': ['count==0'],
    // Registered so the summary carries per-scenario percentiles.
    'http_req_duration{scenario:direct}': ['p(95)>=0'],
    // The SPEC §6 budget as a k6 threshold. A threshold can't subtract one scenario's p95 from another's, so this bounds
    // the gateway's whole p95, baseline included: stricter than the overhead (which handleSummary still reports), and
    // it fails k6's exit code by itself.
    'http_req_duration{scenario:gateway}': [`p(95)<${overheadBudgetMs}`],
  },
};

export function warmup() {
  direct();
  gateway();
}

export function direct() {
  const response = http.post(`${mockUrl}/v1/chat/completions`, body.replace('"mock"', '"mock-model"'), {
    headers: { 'Content-Type': 'application/json' },
  });
  check(response, { 'status is 200': (r) => r.status === 200 });
}

export function gateway() {
  const response = http.post(`${gatewayUrl}/v1/chat/completions`, body, {
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${key}` },
  });
  check(response, { 'status is 200': (r) => r.status === 200 });
}

export function handleSummary(data) {
  const stat = (scenarioName, name) => data.metrics[`http_req_duration{scenario:${scenarioName}}`].values[name];
  const row = (scenarioName) =>
    ['med', 'p(95)', 'p(99)', 'max'].map((name) => stat(scenarioName, name).toFixed(2).padStart(8)).join(' ');
  const allSucceeded = ['direct', 'gateway'].every((name) => data.metrics[`checks{scenario:${name}}`].values.rate === 1);
  const dropped = ['direct', 'gateway']
    .map((name) => data.metrics[`dropped_iterations{scenario:${name}}`]?.values.count ?? 0)
    .reduce((a, b) => a + b, 0);
  const overhead = stat('gateway', 'p(95)') - stat('direct', 'p(95)');
  const gatewayP95 = stat('gateway', 'p(95)');
  // Failed requests have near-zero durations: without this, a run where nothing worked would "pass".
  const verdict = !allSucceeded
    ? 'FAIL (not every request returned 200)'
    : dropped > 0
      ? `FAIL (${dropped} iterations dropped: the rate was not held)`
      : gatewayP95 < overheadBudgetMs
        ? 'PASS'
        : `FAIL (gateway p95 ${gatewayP95.toFixed(2)} ms is not under ${overheadBudgetMs} ms)`;
  const text = [
    '',
    `Gateway overhead, ${rate} req/s for ${duration} per phase after ${warmupDuration} of warm-up (ms)`,
    `             med      p95      p99      max`,
    `direct  ${row('direct')}`,
    `gateway ${row('gateway')}`,
    `p95 overhead: ${overhead.toFixed(2)} ms; gateway p95 ${gatewayP95.toFixed(2)} ms (threshold < ${overheadBudgetMs} ms) ${verdict}`,
    '',
  ].join('\n');
  return {
    stdout: text,
    'summary.json': JSON.stringify({ rate, duration, warmup: warmupDuration, overheadP95Ms: overhead, gatewayP95Ms: gatewayP95, verdict, metrics: data.metrics }, null, 2),
  };
}

function required(name) {
  const value = __ENV[name];
  if (!value) {
    throw new Error(`${name} is required`);
  }
  return value;
}

function seconds(text) {
  const match = /^(\d+)s$/.exec(text);
  if (!match) {
    throw new Error(`DURATION and WARMUP must be whole seconds, e.g. 60s (got ${text})`);
  }
  return Number(match[1]);
}
