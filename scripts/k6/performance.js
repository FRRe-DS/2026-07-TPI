import exec from 'k6/execution';
import http from 'k6/http';
import { Counter, Rate, Trend } from 'k6/metrics';

const vus = __ENV.PERF_VUS ? Number(__ENV.PERF_VUS) : null;
if (vus !== null && ![50, 100, 500, 1000].includes(vus)) {
  throw new Error('PERF_VUS must be 50, 100, 500, or 1000.');
}

function seconds(name, fallback) {
  const value = Number(__ENV[name] ?? fallback);
  if (!Number.isSafeInteger(value) || value < 1) {
    throw new Error(`${name} must be a positive integer in seconds.`);
  }
  return value;
}

const ramp = vus === null ? 0 : seconds('PERF_RAMP_UP_SECONDS', 10);
const steady = vus === null ? 0 : seconds('PERF_STEADY_SECONDS', 45);
const down = vus === null ? 0 : seconds('PERF_RAMP_DOWN_SECONDS', 10);
const requests = new Counter('plateau_requests');
const errors = new Rate('plateau_errors');
const latency = new Trend('plateau_latency', true);

export const options = {
  discardResponseBodies: true,
  ...(vus === null ? {} : {
    scenarios: {
      performance: {
        executor: 'ramping-vus',
        startVUs: 0,
        stages: [
          { duration: `${ramp}s`, target: vus },
          { duration: `${steady}s`, target: vus },
          { duration: `${down}s`, target: 0 },
        ],
        gracefulRampDown: '15s',
        gracefulStop: '15s',
      },
    },
    summaryTrendStats: ['avg', 'med', 'p(90)', 'p(95)', 'p(99)', 'max'],
    // The QR URL contains a fresh trip ID; keep the stable name instead.
    systemTags: ['proto', 'subproto', 'status', 'method', 'name', 'group', 'check',
      'error', 'error_code', 'tls_version', 'scenario', 'service', 'expected_response'],
  }),
};

export function requestOptions(expectedStatus) {
  return vus === null ? {} : { timeout: '10s', responseCallback: http.expectedStatuses(expectedStatus) };
}

export function inPlateau() {
  if (vus === null) return false;
  const elapsed = Date.now() - exec.scenario.startTime;
  return elapsed >= ramp * 1000 && elapsed < (ramp + steady) * 1000;
}

export function recordPlateau(response, expectedStatus, startedInPlateau) {
  if (!startedInPlateau) return;
  requests.add(1);
  errors.add(response.status !== expectedStatus);
  latency.add(response.timings.duration);
}
