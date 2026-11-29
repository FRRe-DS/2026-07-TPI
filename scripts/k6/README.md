# Run M8 load tests at 50, 100, 500, and 1000 VUs

Run k6 with the [load-test Compose override](compose.yml); no host installation or Grafana credentials are needed to generate traffic. Start an **isolated test stack** with a mail sink such as Mailpit. These scripts create QR and notification records. k6 reaches `m8-api:8080` on the API project's default network. Use the same Compose project name for the API and k6 (including the same `-p` value if you set one).

For a measured run with Grafana Cloud, [start the Collector and enable API telemetry](../../observability/README.md). Confirm Grafana receives metrics before measuring. The API sends gRPC to the Collector; the Collector alone gets the Cloud credentials. To use a different OTLP receiver directly, start the API without the Collector override and set `Observabilidad__Habilitada=true`, `M8_OTLP_ENDPOINT`, `M8_OTLP_PROTOCOL` (`grpc` or `http/protobuf`), and, if required, `M8_OTLP_HEADERS` for that receiver.

See the [November 2026 Docker benchmark](RESULTS-2026-11-28.md) for a complete run and the observed limits.

## Run one workload at a time

With the API running, start with a single request per script from the repository root. For notifications, export the token and test recipient [below](#prepare-notification-contacts) first. A plain `docker compose up` does not start k6.

```bash
docker compose -f docker-compose.yml -f scripts/k6/compose.yml run --rm --no-deps k6 run --vus 1 --iterations 1 /scripts/qr.js
docker compose -f docker-compose.yml -f scripts/k6/compose.yml run --rm --no-deps \
  -e ACCESS_TOKEN -e RECIPIENT_ID -e RETRY_RECIPIENT_ID \
  k6 run --vus 1 --iterations 1 /scripts/notifications.js
```

The container uses the API's internal port `8080`; the host-published `API_PORT` is not used. To target a different API, add `-e BASE_URL=<test-url>` before the `k6` service name. Check for a **201** from QR and a **202** from notifications, then verify that the notification actually reached the test inbox.

## Compare the four load levels

Run A (50 VUs), B (100), C (500), and D (1000) **separately for each workload**. Use the same app build, environment, fixtures, timing and telemetry settings for every run. The measured profile starts at zero, ramps to the target in **10 s**, holds it for **45 s**, then ramps down to zero in **10 s**. Each VU waits one second after each request. There are no pass/fail performance thresholds: report degradation rather than hiding it.

```bash
export PERF_VUS=50                     # repeat with 100, 500, and 1000
mkdir -p .k6-results

docker compose -f docker-compose.yml -f scripts/k6/compose.yml run --rm --no-deps -T \
  --user "$(id -u):$(id -g)" -v "$PWD/.k6-results:/results" -e PERF_VUS \
  k6 run --summary-export="/results/qr-${PERF_VUS}.json" /scripts/qr.js

docker compose -f docker-compose.yml -f scripts/k6/compose.yml run --rm --no-deps -T \
  --user "$(id -u):$(id -g)" -v "$PWD/.k6-results:/results" \
  -e PERF_VUS -e ACCESS_TOKEN -e RECIPIENT_ID \
  k6 run --summary-export="/results/notifications-${PERF_VUS}.json" /scripts/notifications.js
```

Run one command at a time and let notifications drain before the next run. For repeatability, agree on timing, an idle host or a separate generator, initial data/volumes, healthy or retry-mixed contacts, and the drain timeout before collecting results. The timing can be overridden with `PERF_RAMP_UP_SECONDS`, `PERF_STEADY_SECONDS`, and `PERF_RAMP_DOWN_SECONDS` (positive integer seconds); pass the same overrides with Compose `-e` flags. Do not mix `--vus` or `--duration` with the measured profile.

If SELinux blocks Docker bind mounts, use a local Compose override with a disposable copy of the scripts mounted at `/scripts:ro,Z` and add `:Z` to the results volume. Do not relabel the entire repository.

| What to record | Where to get it |
| --- | --- |
| Response time | `plateau_latency`: average, p50 (`med` in summary JSON), p90, p95, p99, and maximum, in ms. |
| Throughput | `plateau_requests.count / PERF_STEADY_SECONDS` (45 by default). The rate printed by k6 uses the **entire** run as its denominator; do not use it for the plateau. |
| Errors | `100 × plateau_errors.value`: any response other than 201 (QR) or 202 (notifications), including transport failures. The measured profile uses a 10 s request timeout. |
| Resources | CPU, memory and RX/TX for the API and its dependencies, plus the k6 container if the generator shares the host. Save periodic samples, not only the final snapshot. Docker CPU percentages can exceed 100% on multi-core machines. |
| Module behavior | Before/after deltas for QR outcomes and notification terminal states/retries, peak pending notices, time to drain, and API status/latency trends in Grafana. |

The plateau metrics count requests **started** during the stable window and measure them when they complete. Compare module outcomes over the full run, including ramps and notification drain; those counts do not have the same denominator as the plateau. QR uses a unique trip ID for each POST. Use disposable Redis: QR tokens remain stored beyond their validity.

## Record resources and module outcomes

Use the [M8 dashboard](../../observability/m8-dashboard.json). Save UTC boundaries for the first and last k6 request, and a final timestamp after the last metric export. The Collector runs the Docker sampler; set `M8_METRICS_COMPOSE_PROJECT` to the API project's name before starting it. If Docker sampling is unavailable, save timestamped `docker stats` samples.

Verify baseline samples before starting. Keep other traffic out and wait for at least one confirmed export after the final result. For notifications, check the test recipients have no `PENDIENTE` notices before each load level. If the agreed drain limit is reached, report the outstanding count and isolate or drain it before running the next level.

| Panel | What the percentage counts |
| --- | --- |
| `QR generados correctamente` | `generado` divided by all finalized QR generations. The k6 check is **201 responses divided by all POSTs**, so it also includes requests rejected before generation or lost at the HTTP layer in its denominator. |
| `Notificaciones aceptadas` | `enviada` divided by all finalized notifications. SMTP acceptance is not confirmed delivery; HTTP 202 only means the notification was registered. |
| `Notificaciones con reintentos` | `reintentada=si` divided by all finalized notifications. Each notification is counted once, when it first reaches a terminal state. |

## Prepare notification contacts

- `ACCESS_TOKEN`: export a local API bearer token with `OPERADOR` for the load requests. Use the [existing token helper](../obtener-token.ps1) with the local Keycloak configuration.
- `RECIPIENT_ID`: UUID of a test `CLIENTE` contact with an email address routed to the test sink.
- `RETRY_RECIPIENT_ID` (optional): UUID of a second test `CLIENTE` contact with `cliente@falla.test`. With the default failure marker enabled, every tenth submission goes to this recipient and exercises automatic retries. Leave it unset for baseline load; load alone does not guarantee retries.

If the contacts do not exist, seed them once via the existing event endpoint. The example uses Bash, `curl`, and `uuidgen`. Use a token with `SERVICIO` for this request; if your `ACCESS_TOKEN` has only `OPERADOR`, set `SEED_TOKEN` separately.

```bash
export RECIPIENT_ID="$(uuidgen)"
export RETRY_RECIPIENT_ID="$(uuidgen)"

curl --fail-with-body "${BASE_URL:-http://localhost:8088}/api/v1/eventos" \
  -H "Authorization: Bearer ${SEED_TOKEN:-$ACCESS_TOKEN}" \
  -H 'Content-Type: application/json' --data @- <<JSON
{
  "eventoId": "$(uuidgen)",
  "tipo": "VIAJE_ASIGNADO",
  "origen": "M5",
  "ocurridoEn": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "viajeId": "$(uuidgen)",
  "destinatarios": [
    {"usuarioId": "$RECIPIENT_ID", "rol": "CLIENTE", "email": "load@example.test", "canalesPreferidos": ["EMAIL"]},
    {"usuarioId": "$RETRY_RECIPIENT_ID", "rol": "CLIENTE", "email": "cliente@falla.test", "canalesPreferidos": ["EMAIL"]}
  ]
}
JSON
```

Wait for the seed notifications and the single-request checks to finish and export before starting the measured window. To run a healthy-only baseline, run `unset RETRY_RECIPIENT_ID` before starting k6.

## Check the scripts without traffic

With the API's Compose environment configured, run `docker compose -f docker-compose.yml -f scripts/k6/compose.yml --profile load-test config --quiet k6` to validate the service definition without starting containers.

With Node.js, run `node --experimental-vm-modules --test scripts/k6/smoke.test.mjs` to check the request and retry-selection logic with stubbed k6 APIs. This does not replace the single-request check against the test stack.
