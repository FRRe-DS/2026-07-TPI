import { check, sleep } from 'k6';
import exec from 'k6/execution';
import http from 'k6/http';
import { Counter, Gauge, Rate, Trend } from 'k6/metrics';

const vus = __ENV.PERF_VUS ? Number(__ENV.PERF_VUS) : null;
if (vus !== null && ![50, 100, 500, 1000].includes(vus)) {
  throw new Error('PERF_VUS must be 50, 100, 500, or 1000.');
}

function positiveSeconds(name, fallback) {
  const value = Number(__ENV[name] ?? fallback);
  if (!Number.isSafeInteger(value) || value < 1) {
    throw new Error(`${name} must be a positive integer in seconds.`);
  }
  return value;
}

const rampUp = vus === null ? 0 : positiveSeconds('PERF_RAMP_UP_SECONDS', 10);
const steady = vus === null ? 0 : positiveSeconds('PERF_STEADY_SECONDS', 45);
const rampDown = vus === null ? 0 : positiveSeconds('PERF_RAMP_DOWN_SECONDS', 10);

const plateauRequests = new Counter('plateau_requests');
const plateauErrors = new Rate('plateau_errors');
const plateauLatency = new Trend('plateau_latency', true);
const qrGenerationTotal = new Counter('qr_generation_total');
const qrGenerationSuccess = new Counter('qr_generation_success');
const notificationsTotal = new Counter('notifications_total');
const notificationsSuccess = new Counter('notifications_success');
const notificationsRetried = new Counter('notifications_retried');
const journeyCompleted = new Rate('journey_completed');
const notificationBacklog = new Gauge('notification_backlog');

const baseUrl = (__ENV.BASE_URL || 'http://localhost:8088').replace(/\/+$/, '');
const notificationsPath = '/api/v1/notificaciones';
const isUuid = (value) => typeof value === 'string' && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value);

export const options = vus === null
  ? {
      discardResponseBodies: true,
      summaryTrendStats: ['avg', 'med', 'p(90)', 'p(95)', 'p(99)', 'max'],
      thresholds: { journey_completed: ['rate==1'] },
    }
  : {
      discardResponseBodies: true,
      scenarios: {
        performance: {
          executor: 'ramping-vus',
          startVUs: 0,
          stages: [
            { duration: `${rampUp}s`, target: vus },
            { duration: `${steady}s`, target: vus },
            { duration: `${rampDown}s`, target: 0 },
          ],
          gracefulRampDown: '15s',
          gracefulStop: '15s',
        },
      },
      summaryTrendStats: ['avg', 'med', 'p(90)', 'p(95)', 'p(99)', 'max'],
      // Strip per-trip URLs from metric tags to keep cardinality bounded.
      systemTags: [
        'proto', 'subproto', 'status', 'method', 'name', 'group', 'check',
        'error', 'error_code', 'tls_version', 'scenario', 'service', 'expected_response',
      ],
    };

export function handleSummary(data) {
  // Keep the default summary output while stripping the bearer token from setup_data.
  delete data.setup_data;
}

function inPlateau() {
  if (vus === null) return false;
  const elapsed = Date.now() - exec.scenario.startTime;
  return elapsed >= rampUp * 1000 && elapsed < (rampUp + steady) * 1000;
}

function recordPlateau(response, expectedStatus, startedInPlateau) {
  if (!startedInPlateau) return;
  plateauRequests.add(1);
  plateauErrors.add(response.status !== expectedStatus);
  plateauLatency.add(response.timings.duration);
}

function call(method, path, name, expected, { token, body, idempotent, json = true } = {}) {
  const headers = {};
  if (token) headers.Authorization = `Bearer ${token}`;
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  if (idempotent) headers['Idempotency-Key'] = crypto.randomUUID();
  return http.request(method, `${baseUrl}${path}`, body === undefined ? null : JSON.stringify(body), {
    timeout: '10s',
    redirects: 0,
    headers,
    responseCallback: http.expectedStatuses(expected),
    tags: { name },
    responseType: json ? 'text' : 'none',
  });
}

function readJson(response) {
  try {
    return response.json();
  } catch {
    return null;
  }
}

function step(method, path, name, expectedStatus, validateBody, args) {
  const startedInPlateau = inPlateau();
  const response = call(method, path, name, expectedStatus, args);
  recordPlateau(response, expectedStatus, startedInPlateau);
  if (!check(response, { [`${name} returns ${expectedStatus}`]: (r) => r.status === expectedStatus })) {
    return null;
  }
  const body = readJson(response);
  return check(body, { [`${name} returns the expected body`]: validateBody }) ? body : null;
}

function referencesTrip(body, tripId) {
  return body?.referencia?.tipo === 'VIAJE' && body.referencia.id === tripId;
}

export function setup() {
  const token = __ENV.ACCESS_TOKEN;
  if (!token) {
    throw new Error('Set ACCESS_TOKEN before running mixed.js.');
  }
  const configuredRecipient = __ENV.RECIPIENT_ID;
  if (configuredRecipient && !isUuid(configuredRecipient)) {
    throw new Error('RECIPIENT_ID must be a valid UUID.');
  }
  const recipientId = configuredRecipient || crypto.randomUUID();
  const response = call('POST', '/api/v1/eventos', 'seed test recipient', 202, {
    token,
    json: false,
    body: {
      eventoId: crypto.randomUUID(),
      tipo: 'VIAJE_ASIGNADO',
      origen: 'M5',
      ocurridoEn: new Date().toISOString(),
      viajeId: crypto.randomUUID(),
      destinatarios: [
        { usuarioId: recipientId, rol: 'CLIENTE', email: 'load@example.test', canalesPreferidos: ['EMAIL'] },
      ],
    },
  });
  if (response.status !== 202) {
    throw new Error(`Could not seed the test recipient (HTTP ${response.status}).`);
  }
  return { token, recipientId };
}

export default function ({ token, recipientId }) {
  let completed = false;
  try {
    const tripId = crypto.randomUUID();

    // 1. Passenger requests a QR for a new trip.
    const qr = step(
      'POST',
      `/api/v1/viajes/${tripId}/qr`,
      'POST /api/v1/viajes/{viajeId}/qr',
      201,
      (body) => body?.viajeId === tripId && isUuid(body.qrId) && typeof body.token === 'string' && body.token.length > 0,
      { body: { clienteId: recipientId, validezSegundos: 30 } },
    );
    qrGenerationTotal.add(1);
    qrGenerationSuccess.add(qr !== null ? 1 : 0);
    if (!qr) return;

    // 2. Driver validates that same QR using the returned token.
    const validation = step(
      'POST',
      '/api/v1/qr/validaciones',
      'POST /api/v1/qr/validaciones',
      200,
      (body) => body?.viajeId === tripId && body.qrId === qr.qrId && Number.isFinite(Date.parse(body.usadoEn)),
      { body: { token: qr.token, viajeId: tripId } },
    );
    if (!validation) return;

    // 3. App requests an email notification for the passenger.
    const notification = step(
      'POST',
      notificationsPath,
      'POST /api/v1/notificaciones',
      202,
      (body) => referencesTrip(body, tripId) && isUuid(body.notificacionId),
      {
        token,
        idempotent: true,
        body: {
          destinatarioId: recipientId,
          rol: 'CLIENTE',
          canal: 'EMAIL',
          asunto: 'QR validado',
          mensaje: 'Se validó el QR de tu viaje.',
          referencia: { tipo: 'VIAJE', id: tripId },
        },
      },
    );
    notificationsTotal.add(1);
    notificationsSuccess.add(notification !== null ? 1 : 0);
    if (!notification) {
      notificationsRetried.add(0);
      return;
    }

    // 4. Passenger checks the status of that notification.
    const notificationId = notification.notificacionId;
    const statusBody = step(
      'GET',
      `${notificationsPath}/${notificationId}`,
      'GET /api/v1/notificaciones/{notificacionId}',
      200,
      (body) => body?.notificacionId === notificationId && referencesTrip(body, tripId),
      { token },
    );
    notificationsRetried.add((statusBody?.intentos ?? 0) > 1 ? 1 : 0);
    completed = statusBody !== null;
  } finally {
    journeyCompleted.add(completed);
    sleep(1);
  }
}

export function teardown(data) {
  if (!data) return;
  const pendingPath = `${notificationsPath}?destinatarioId=${data.recipientId}&estado=PENDIENTE&size=1`;
  let pending = -1;
  for (let attempt = 0; attempt < 6; attempt++) {
    const res = call('GET', pendingPath, 'observe notification backlog', 200, { token: data.token });
    const total = res.status === 200 ? readJson(res)?.totalElementos : null;
    pending = Number.isInteger(total) && total >= 0 ? total : -1;
    if (pending === 0) break;
    if (attempt < 5) sleep(5);
  }
  notificationBacklog.add(pending);
  if (pending !== 0) {
    console.warn(pending < 0 ? 'Notification backlog unavailable.' : `Notification backlog: ${pending} pending.`);
  }
}
