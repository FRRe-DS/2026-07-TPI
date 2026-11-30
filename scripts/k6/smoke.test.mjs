import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { createContext, SourceTextModule, SyntheticModule } from 'node:vm';

const uuid = '[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}';
const fixedId = '00000000-0000-4000-8000-000000000001';

// Execute mixed.js with k6 stubs so tests never send traffic to M8.
async function runMixed({ env = {}, iterations = 1, elapsedMs = [], respond, summary, teardown = false } = {}) {
  const requests = [];
  const checks = [];
  const pauses = [];
  const samples = [];
  const scenario = { iterationInTest: 0, startTime: 1000 };
  const context = createContext({
    __ENV: env,
    crypto: { randomUUID },
    console,
    Date: class extends Date {
      static now() { return scenario.startTime + (elapsedMs[scenario.iterationInTest] ?? 0); }
    },
  });
  class Metric {
    constructor(name) { this.name = name; }
    add(value) { samples.push([this.name, value]); }
  }
  const imports = {
    k6: {
      check: (response, predicates) => {
        const results = Object.values(predicates).map((predicate) => Boolean(predicate(response)));
        checks.push(...results);
        return results.every(Boolean);
      },
      sleep: (seconds) => pauses.push(seconds),
    },
    'k6/execution': { default: { scenario, test: { abort(message) { throw new Error(message); } } } },
    'k6/metrics': { Counter: Metric, Rate: Metric, Trend: Metric, Gauge: Metric },
    'k6/http': {
      default: {
        expectedStatuses: (status) => (response) => response.status === status,
        request,
      },
    },
  };
  function request(method, url, body, params) {
    const entry = { method, url, body: typeof body === 'string' ? JSON.parse(body) : body, params };
    requests.push(entry);
    const result = respond?.(entry) ?? { status: 200 };
    return {
      ...result,
      timings: { duration: 12.5 },
      json: (selector) => (selector ? result.payload?.[selector] : result.payload),
    };
  }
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
  const module = await load('mixed.js');
  await module.link(load);
  await module.evaluate();
  const data = module.namespace.setup?.();
  for (scenario.iterationInTest = 0; scenario.iterationInTest < iterations; scenario.iterationInTest++) {
    module.namespace.default(data);
  }
  if (teardown) module.namespace.teardown(data);
  if (summary) {
    summary.setup_data = data;
    assert.equal(module.namespace.handleSummary?.(summary), undefined);
  }
  return { requests, checks, pauses, samples, options: JSON.parse(JSON.stringify(module.namespace.options)) };
}

function happyResponder(onSeed) {
  let recipientId;
  let tripId;
  let reference;
  return ({ method, url, body, params }) => {
    const { pathname, searchParams } = new URL(url);
    if (pathname === '/api/v1/eventos') {
      assert.equal(params.headers.Authorization, 'Bearer issued-token');
      recipientId = body.destinatarios[0].usuarioId;
      assert.equal(body.destinatarios[0].email, 'load@example.test');
      onSeed?.(recipientId);
      return { status: 202 };
    }
    if (pathname.endsWith('/qr')) {
      assert.equal(params.headers.Authorization, undefined);
      tripId = pathname.split('/')[4];
      assert.equal(body.clienteId, recipientId);
      assert.equal(body.validezSegundos, 30);
      return { status: 201, payload: { qrId: fixedId, viajeId: tripId, token: 'sample-qr' } };
    }
    if (pathname.endsWith('/validaciones')) {
      assert.equal(params.headers.Authorization, undefined);
      assert.deepEqual(body, { token: 'sample-qr', viajeId: tripId });
      return { status: 200, payload: { qrId: fixedId, viajeId: tripId, usadoEn: '2026-01-01T00:00:00Z' } };
    }
    assert.equal(params.headers.Authorization, 'Bearer issued-token');
    if (method === 'POST') {
      assert.equal(pathname, '/api/v1/notificaciones');
      assert.equal(body.destinatarioId, recipientId);
      assert.equal(body.rol, 'CLIENTE');
      assert.equal(body.canal, 'EMAIL');
      reference = { tipo: 'VIAJE', id: tripId };
      assert.deepEqual(body.referencia, reference);
      assert.match(params.headers['Idempotency-Key'], new RegExp(`^${uuid}$`));
      return { status: 202, payload: { notificacionId: fixedId, referencia: reference } };
    }
    assert.equal(method, 'GET');
    if (pathname === '/api/v1/notificaciones') {
      assert.equal(searchParams.get('destinatarioId'), recipientId);
      assert.equal(searchParams.get('estado'), 'PENDIENTE');
      return { status: 200, payload: { totalElementos: 0 } };
    }
    assert.equal(pathname, `/api/v1/notificaciones/${fixedId}`);
    return { status: 200, payload: { notificacionId: fixedId, referencia: reference } };
  };
}

test('mixed seeds a recipient, completes the 4-step journey, sleeps 1s, and checks recipient backlog', async () => {
  const { requests, samples, checks, pauses } = await runMixed({
    env: { ACCESS_TOKEN: 'issued-token' },
    iterations: 1,
    teardown: true,
    respond: happyResponder(),
  });
  assert.deepEqual(
    requests.map((r) => `${r.method} ${new URL(r.url).pathname}`),
    [
      'POST /api/v1/eventos',
      requests[1].method + ' ' + new URL(requests[1].url).pathname,
      'POST /api/v1/qr/validaciones',
      'POST /api/v1/notificaciones',
      `GET /api/v1/notificaciones/${fixedId}`,
      'GET /api/v1/notificaciones',
    ],
  );
  assert.match(new URL(requests[1].url).pathname, new RegExp(`^/api/v1/viajes/${uuid}/qr$`));
  assert.deepEqual(samples, [
    ['qr_generation_total', 1],
    ['qr_generation_success', 1],
    ['notifications_total', 1],
    ['notifications_success', 1],
    ['notifications_retried', 0],
    ['journey_completed', true],
    ['notification_backlog', 0],
  ]);
  assert.deepEqual(pauses, [1]);
  assert.equal(checks.length, 8);
  assert.ok(checks.every(Boolean));
});

test('mixed skips dependent steps when any step fails and records counters', async () => {
  for (const [failMethod, failPath, expectedJourneyCalls, expectedSamples] of [
    ['POST', '/qr', 1, [
      ['qr_generation_total', 1],
      ['qr_generation_success', 0],
      ['journey_completed', false],
    ]],
    ['POST', '/validaciones', 2, [
      ['qr_generation_total', 1],
      ['qr_generation_success', 1],
      ['journey_completed', false],
    ]],
    ['POST', '/notificaciones', 3, [
      ['qr_generation_total', 1],
      ['qr_generation_success', 1],
      ['notifications_total', 1],
      ['notifications_success', 0],
      ['notifications_retried', 0],
      ['journey_completed', false],
    ]],
    ['GET', `/notificaciones/${fixedId}`, 4, [
      ['qr_generation_total', 1],
      ['qr_generation_success', 1],
      ['notifications_total', 1],
      ['notifications_success', 1],
      ['notifications_retried', 0],
      ['journey_completed', false],
    ]],
  ]) {
    const base = happyResponder();
    const { requests, samples, pauses } = await runMixed({
      env: { ACCESS_TOKEN: 'issued-token' },
      iterations: 1,
      respond: (entry) => {
        const { pathname } = new URL(entry.url);
        if (pathname.endsWith(failPath) && entry.method === failMethod) {
          return { status: 500, payload: null };
        }
        return base(entry);
      },
    });
    // 1 setup seed + expectedJourneyCalls before short-circuiting.
    assert.equal(requests.length, 1 + expectedJourneyCalls);
    assert.deepEqual(samples, expectedSamples);
    assert.deepEqual(pauses, [1]);
  }
});

test('mixed records notifications_retried when step 4 reports intentos > 1', async () => {
  const base = happyResponder();
  const { samples } = await runMixed({
    env: { ACCESS_TOKEN: 'issued-token' },
    iterations: 1,
    respond: (entry) => {
      const { pathname } = new URL(entry.url);
      if (entry.method === 'GET' && pathname === `/api/v1/notificaciones/${fixedId}`) {
        const result = base(entry);
        return { ...result, payload: { ...result.payload, intentos: 2 } };
      }
      return base(entry);
    },
  });
  assert.deepEqual(samples, [
    ['qr_generation_total', 1],
    ['qr_generation_success', 1],
    ['notifications_total', 1],
    ['notifications_success', 1],
    ['notifications_retried', 1],
    ['journey_completed', true],
  ]);
});

test('setup reuses RECIPIENT_ID when valid and rejects invalid RECIPIENT_ID', async () => {
  const { requests } = await runMixed({
    env: { ACCESS_TOKEN: 'issued-token', RECIPIENT_ID: fixedId },
    iterations: 1,
    respond: happyResponder((seededId) => assert.equal(seededId, fixedId)),
  });
  assert.equal(requests[1].body.clienteId, fixedId);
  await assert.rejects(
    runMixed({ env: { ACCESS_TOKEN: 'issued-token', RECIPIENT_ID: 'not-a-uuid' }, iterations: 0 }),
    /RECIPIENT_ID must be a valid UUID/,
  );
});

test('setup fails fast when ACCESS_TOKEN is missing or recipient seeding fails', async () => {
  await assert.rejects(runMixed({ iterations: 0 }), /ACCESS_TOKEN/);
  await assert.rejects(
    runMixed({
      env: { ACCESS_TOKEN: 'issued-token' },
      iterations: 0,
      respond: () => ({ status: 403 }),
    }),
    /HTTP 403/,
  );
});

test('handleSummary deletes setup_data without replacing the default summary object', async () => {
  const summary = { metrics: { http_reqs: { values: { count: 1 } } } };
  await runMixed({
    env: { ACCESS_TOKEN: 'issued-token' },
    iterations: 0,
    respond: () => ({ status: 202 }),
    summary,
  });
  assert.deepEqual(summary, { metrics: { http_reqs: { values: { count: 1 } } } });
});

test('smoke options include summaryTrendStats without performance scenarios', async () => {
  const { options } = await runMixed({
    env: { ACCESS_TOKEN: 'issued-token' },
    iterations: 0,
    respond: () => ({ status: 202 }),
  });
  assert.deepEqual(options.summaryTrendStats, ['avg', 'med', 'p(90)', 'p(95)', 'p(99)', 'max']);
  assert.equal(options.scenarios, undefined);
});

test('all four load levels configure ramping-vus stages, percentiles, and no thresholds', async () => {
  for (const vus of [50, 100, 500, 1000]) {
    const { options } = await runMixed({
      env: { PERF_VUS: String(vus), ACCESS_TOKEN: 'issued-token' },
      iterations: 0,
      respond: () => ({ status: 202 }),
    });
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
});

test('plateau metrics record requests started in steady state and exclude ramps', async () => {
  const env = {
    ACCESS_TOKEN: 'issued-token',
    PERF_VUS: '50',
    PERF_RAMP_UP_SECONDS: '2',
    PERF_STEADY_SECONDS: '4',
    PERF_RAMP_DOWN_SECONDS: '3',
  };
  const { options, samples } = await runMixed({
    env,
    iterations: 3,
    elapsedMs: [1999, 2000, 6000],
    respond: ({ method, url }) => {
      const { pathname } = new URL(url);
      if (pathname === '/api/v1/eventos') return { status: 202 };
      // Fail step 1 immediately so each iteration sends exactly 1 measured request.
      if (method === 'POST' && pathname.endsWith('/qr')) return { status: 503 };
      return { status: 200 };
    },
  });
  assert.deepEqual(options.scenarios.performance.stages.map(({ duration }) => duration), ['2s', '4s', '3s']);
  assert.deepEqual(samples.filter(([name]) => name === 'plateau_requests'), [['plateau_requests', 1]]);
  assert.deepEqual(samples.filter(([name]) => name === 'plateau_errors'), [['plateau_errors', true]]);
  assert.deepEqual(samples.filter(([name]) => name === 'plateau_latency'), [['plateau_latency', 12.5]]);
});

test('invalid PERF_VUS and invalid phase durations throw', async () => {
  await assert.rejects(runMixed({ env: { PERF_VUS: '75' }, iterations: 0 }), /PERF_VUS/);
  await assert.rejects(
    runMixed({ env: { PERF_VUS: '50', PERF_STEADY_SECONDS: '0' }, iterations: 0 }),
    /PERF_STEADY_SECONDS/,
  );
});
