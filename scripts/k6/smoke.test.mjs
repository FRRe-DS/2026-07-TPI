import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { createContext, SourceTextModule, SyntheticModule } from 'node:vm';

const uuid = '[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}';
const recipient = '00000000-0000-4000-8000-000000000001';
const retryRecipient = '00000000-0000-4000-8000-000000000002';

// Execute the scripts with k6 stubs so checks never send traffic to M8.
async function run(script, { env = {}, statuses }) {
  const requests = [];
  const checks = [];
  const pauses = [];
  const scenario = { iterationInTest: 0 };
  const context = createContext({ __ENV: env, crypto: { randomUUID } });
  const imports = {
    k6: {
      check: (response, predicates) => checks.push(...Object.values(predicates).map((predicate) => predicate(response))),
      sleep: (seconds) => pauses.push(seconds),
    },
    'k6/execution': { default: { scenario } },
    'k6/http': {
      default: {
        post(url, body, params) {
          requests.push({ url, body: JSON.parse(body), params });
          return { status: statuses[scenario.iterationInTest] };
        },
      },
    },
  };
  const source = await readFile(new URL(script, import.meta.url), 'utf8');
  const module = new SourceTextModule(source, { context });
  await module.link((specifier) => {
    const exports = imports[specifier];
    return new SyntheticModule(Object.keys(exports), function () {
      for (const [name, value] of Object.entries(exports)) this.setExport(name, value);
    }, { context });
  });
  await module.evaluate();
  for (scenario.iterationInTest = 0; scenario.iterationInTest < statuses.length; scenario.iterationInTest++) {
    module.namespace.default();
  }
  return { requests, checks, pauses };
}

test('QR submits independent trips and separates created responses from HTTP failures', async () => {
  const { requests, checks, pauses } = await run('qr.js', { statuses: [201, 503] });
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
