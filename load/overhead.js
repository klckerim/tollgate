// Gateway overhead (SPEC §6): the same request at the same rate, first straight to MockProvider (baseline), then
// through the gateway with the `mock` alias. Overhead = p95(gateway) - p95(direct); both include the same Docker
// network hop, which the subtraction removes. Run through run-overhead.sh.
import http from 'k6/http';
import { check } from 'k6';

const rate = Number(__ENV.RATE || 50);
const duration = __ENV.DURATION || '60s';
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
    direct: scenario('direct', '0s'),
    // A short gap so the two phases never overlap.
    gateway: scenario('gateway', `${seconds(duration) + 5}s`),
  },
  thresholds: {
    // Every request must succeed: a 429 or 5xx would measure the wrong path.
    'checks{scenario:direct}': ['rate==1'],
    'checks{scenario:gateway}': ['rate==1'],
    // k6 couldn't keep the rate (VU cap, slow target): the run measured less load than it claims.
    dropped_iterations: ['count==0'],
    // Registered so the summary carries per-scenario percentiles; the overhead itself is checked in handleSummary.
    'http_req_duration{scenario:direct}': ['p(95)>=0'],
    'http_req_duration{scenario:gateway}': ['p(95)>=0'],
  },
};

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
  const dropped = data.metrics.dropped_iterations?.values.count ?? 0;
  const overhead = stat('gateway', 'p(95)') - stat('direct', 'p(95)');
  // Failed requests have near-zero durations: without this, a run where nothing worked would "pass".
  const verdict = !allSucceeded
    ? 'FAIL (not every request returned 200)'
    : dropped > 0
      ? `FAIL (${dropped} iterations dropped: the rate was not held)`
      : overhead < overheadBudgetMs
        ? 'PASS'
        : 'FAIL';
  const text = [
    '',
    `Gateway overhead, ${rate} req/s for ${duration} per phase (ms)`,
    `             med      p95      p99      max`,
    `direct  ${row('direct')}`,
    `gateway ${row('gateway')}`,
    `p95 overhead: ${overhead.toFixed(2)} ms (budget < ${overheadBudgetMs} ms) ${verdict}`,
    '',
  ].join('\n');
  return { stdout: text, 'summary.json': JSON.stringify({ rate, duration, overheadP95Ms: overhead, verdict, metrics: data.metrics }, null, 2) };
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
    throw new Error(`DURATION must be whole seconds, e.g. 60s (got ${text})`);
  }
  return Number(match[1]);
}
