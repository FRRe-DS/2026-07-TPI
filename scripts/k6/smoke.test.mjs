import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { createContext, SourceTextModule, SyntheticModule } from 'node:vm';

const uuid = '[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}';
const recipient = '00000000-0000-4000-8000-000000000001';
const retryRecipient = '00000000-0000-4000-8000-000000000002';

// Execute the scripts with k6 stubs so checks never send traffic to M8.
async function run(script, { env = {}, statuses, elapsedMs = [] }) {
  const requests = [];
  const checks = [];
  const pauses = [];
  const samples = [];
  const scenario = { iterationInTest: 0, startTime: 1000 };
  const context = createContext({
    __ENV: env,
    crypto: { randomUUID },
    Date: { now: () => scenario.startTime + (elapsedMs[scenario.iterationInTest] ?? 0) },
  });
  class Metric {
    constructor(name) { this.name = name; }
    add(value) { samples.push([this.name, value]); }
  }
  const imports = {
    k6: {
      check: (response, predicates) => checks.push(...Object.values(predicates).map((predicate) => predicate(response))),
      sleep: (seconds) => pauses.push(seconds),
    },
    'k6/execution': { default: { scenario } },
    'k6/metrics': { Counter: Metric, Rate: Metric, Trend: Metric },
    'k6/http': {
      default: {
        expectedStatuses: (status) => (response) => response.status === status,
        post(url, body, params) {
          requests.push({ url, body: JSON.parse(body), params });
          return { status: statuses[scenario.iterationInTest], timings: { duration: 12.5 } };
        },
      },
    },
  };
  const modules = new Map();
  async function load(specifier) {
    if (modules.has(specifier)) return modules.get(specifier);
    const exports = imports[specifier];
    const module = exports
      ? new SyntheticModule(Object.keys(exports), function () {
        for (const [name, value] of Object.entries(exports)) this.setExport(name, value);
      }, { context })
      : new SourceTextModule(await readFile(new URL(specifier, import.meta.url), 'utf8'), { context });
    modules.set(specifier, module);
    return module;
  }
  const module = await load(script);
  await module.link(load);
  await module.evaluate();
  for (scenario.iterationInTest = 0; scenario.iterationInTest < statuses.length; scenario.iterationInTest++) {
    module.namespace.default();
  }
  return { requests, checks, pauses, samples, options: JSON.parse(JSON.stringify(module.namespace.options)) };
}

test('QR submits independent trips and separates created responses from HTTP failures', async () => {
  const { requests, checks, pauses, samples, options } = await run('qr.js', { statuses: [201, 503] });
  assert.deepEqual(options, { discardResponseBodies: true });
  assert.deepEqual(samples, []);
  assert.equal(new Set(requests.map(({ url }) => url)).size, 2);
  for (const { url, body, params } of requests) {
    assert.match(url, new RegExp(`^http://localhost:8088/api/v1/viajes/${uuid}/qr$`));
    assert.match(body.clienteId, new RegExp(`^${uuid}$`));
    assert.equal(body.validezSegundos, 30);
    assert.equal(params.tags.name, 'POST /api/v1/viajes/{viajeId}/qr');
  }
  assert.deepEqual(checks, [true, false]);
  assert.deepEqual(pauses, [1, 1]);
});

test('notifications submit distinct jobs and route every tenth to the retry fixture', async () => {
  const env = { ACCESS_TOKEN: 'test-token', RECIPIENT_ID: recipient, RETRY_RECIPIENT_ID: retryRecipient };
  const { requests, checks, pauses } = await run('notifications.js', { env, statuses: [401, ...Array(10).fill(202)] });
  assert.deepEqual(requests.map(({ body }) => body.destinatarioId), [...Array(9).fill(recipient), retryRecipient, recipient]);
  const keys = requests.map(({ params }) => params.headers['Idempotency-Key']);
  assert.equal(new Set(keys).size, 11);
  for (const { url, body, params } of requests) {
    assert.equal(url, 'http://localhost:8088/api/v1/notificaciones');
    assert.equal(params.headers.Authorization, 'Bearer test-token');
    assert.equal(params.headers['Content-Type'], 'application/json');
    assert.equal(body.rol, 'CLIENTE');
    assert.equal(body.canal, 'EMAIL');
    assert.ok(body.asunto && body.mensaje);
  }
  assert.deepEqual(checks, [false, ...Array(10).fill(true)]);
  assert.deepEqual(pauses, Array(11).fill(1));
});

test('notifications require a token and a seeded recipient before starting', async () => {
  await assert.rejects(run('notifications.js', { statuses: [] }), /Set ACCESS_TOKEN and RECIPIENT_ID/);
});

test('both workloads opt into independent progressive profiles at all four load levels', async () => {
  for (const script of ['qr.js', 'notifications.js']) {
    for (const vus of [50, 100, 500, 1000]) {
      const env = { PERF_VUS: String(vus), ACCESS_TOKEN: 'test-token', RECIPIENT_ID: recipient };
      const { options } = await run(script, { env, statuses: [] });
      assert.deepEqual(options.scenarios.performance.stages, [
        { duration: '10s', target: vus },
        { duration: '45s', target: vus },
        { duration: '10s', target: 0 },
      ]);
      assert.equal(options.scenarios.performance.executor, 'ramping-vus');
      assert.equal(options.scenarios.performance.startVUs, 0);
      assert.deepEqual(options.summaryTrendStats, ['avg', 'med', 'p(90)', 'p(95)', 'p(99)', 'max']);
      assert.equal(options.systemTags.includes('url'), false);
      assert.equal(options.thresholds, undefined);
    }
  }
});

test('plateau records all completed attempts and exact-status errors, excluding both ramps', async () => {
  const env = { PERF_VUS: '50', PERF_RAMP_UP_SECONDS: '2', PERF_STEADY_SECONDS: '4', PERF_RAMP_DOWN_SECONDS: '3' };
  const { requests, options, samples } = await run('qr.js', {
    env,
    elapsedMs: [1999, 2000, 4000, 5999, 6000],
    statuses: [201, 201, 200, 0, 503],
  });
  assert.deepEqual(options.scenarios.performance.stages.map(({ duration }) => duration), ['2s', '4s', '3s']);
  assert.deepEqual(samples.filter(([metric]) => metric === 'plateau_requests').map(([, value]) => value), [1, 1, 1]);
  assert.deepEqual(samples.filter(([metric]) => metric === 'plateau_errors').map(([, value]) => value), [false, true, true]);
  assert.deepEqual(samples.filter(([metric]) => metric === 'plateau_latency').map(([, value]) => value), [12.5, 12.5, 12.5]);
  assert.equal(requests[1].params.responseCallback({ status: 201 }), true);
  assert.equal(requests[1].params.responseCallback({ status: 200 }), false);
  assert.equal(requests[1].params.timeout, '10s');
});

test('performance options reject unsupported concurrency and invalid phase lengths', async () => {
  await assert.rejects(run('qr.js', { env: { PERF_VUS: '75' }, statuses: [] }), /PERF_VUS/);
  await assert.rejects(run('qr.js', {
    env: { PERF_VUS: '50', PERF_STEADY_SECONDS: '0' },
    statuses: [],
  }), /PERF_STEADY_SECONDS/);
});
