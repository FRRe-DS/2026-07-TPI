# M8 Performance Tests (Grafana k6)

Run the full k6 load suite against an **already running** M8 stack (`docker compose up`) and external Keycloak (`localhost:8080`). No new containers are created.

## Prerequisites

- M8 stack running (`docker compose up`), healthy at `http://localhost:8088` (or `API_PORT` / `BASE_URL`).
- Course Keycloak running at `http://localhost:8080/realms/ds-2026-realm`.
- `KEYCLOAK_CLIENT_SECRET` set in `.env` (or exported in your shell) for client **`grupo-07`** (mapped to `SERVICIO` and `OPERADOR` in development).
- Local `k6` binary in `PATH`, Python 3.10+, and optional `docker` CLI for `docker stats` sampling.

## Run the suite

```bash
python3 scripts/k6/run_suite.py
```

Useful flags:

- `--smoke-only`: run only the 1-VU smoke iteration and exit before the load levels.
- `--base-url URL`: override the API base URL (default: `http://localhost:8088`).

Before each phase, `run_suite.py` checks `GET /health`, requests a fresh `grupo-07` token via `client_credentials`, runs `scripts/k6/mixed.js` directly with host `k6`, and samples container CPU/memory/network via `docker stats --no-stream`.

## Simulated VU Journey

Each VU iteration simulates one complete trip flow in sequence, skipping dependent steps if an earlier step fails, then sleeps 1 second:

1. **Passenger requests QR:** `POST /api/v1/viajes/{viajeId}/qr` (`201`)
2. **Driver validates QR:** `POST /api/v1/qr/validaciones` (`200`) using the returned `token`
3. **App requests email notification:** `POST /api/v1/notificaciones` (`202`)
4. **Passenger checks notification status:** `GET /api/v1/notificaciones/{notificacionId}` (`200`)

## Scenarios and Outputs

After a passing 1-VU smoke check, the runner executes four progressive scenarios (`10s` ramp-up / `45s` steady plateau / `10s` ramp-down, `10s` request timeout, no pass/fail thresholds so degradation is measured rather than hidden):

| Scenario | Concurrency | What is recorded |
| --- | --- | --- |
| A - Base | 50 VUs | Latency percentiles, RPS, error %, module backlog, container stats |
| B - Intermedio | 100 VUs | Changes relative to baseline |
| C - Alto | 500 VUs | Degradation, saturation, and error rate |
| D - Extremo | 1000 VUs | Observed limit, behavior, and bottlenecks |

Artifacts are written under `.k6-results/m8-k6-<id>/` while each phase streams native k6 output to the terminal (with live colors on interactive TTYs and `--quiet` summary output in non-TTY runs):

- `report.json`: consolidated metrics (`iterations`, `journey_success_rate`, `requests_per_second`, `successful_requests_per_second`, `http_error_percent`, `latency_ms` `avg`/`p50`/`p90`/`p95`/`p99`/`max`, `notification_backlog`, `module_metrics`, and `resources`).
- `summary.md`: Markdown summary tables (also printed to stdout).
- `<phase>.json` and `<phase>.log`: raw k6 summary exports and ANSI-stripped console logs per phase.

### Module metrics collected per phase

- **k6 live custom counters & rates:** `qr_generation_total`, `qr_generation_success`, `notifications_total`, `notifications_success`, `notifications_retried`, `journey_completed`, `plateau_requests`, `plateau_errors`, `plateau_latency`, and `notification_backlog`.
- **QR generation success rate (`qr_generation.success_rate_percent`):** percentage of Step 1 `POST /api/v1/viajes/{viajeId}/qr` requests returning `201` with a valid QR payload (`qr_generation_success / qr_generation_total`).
- **Notification success rate (`notifications.success_rate_percent`):** `sent / (sent + failed) * 100` queried read-only from `m8-postgres` for that phase's `RECIPIENT_ID`.
- **Notification retry rate (`notifications.retry_rate_percent`):** `retried / (sent + failed) * 100` (terminal notifications with `Intentos > 1`) queried read-only from `m8-postgres` for that phase's `RECIPIENT_ID`.

## Verify scripts without traffic

```bash
PYTHONPATH=scripts/k6 python3 -m unittest discover -s scripts/k6 -p 'test_*.py' -v
node --experimental-vm-modules --test scripts/k6/smoke.test.mjs
k6 inspect -e PERF_VUS=50 scripts/k6/mixed.js
```
