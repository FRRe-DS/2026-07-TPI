# Run M8 load tests at 50, 100, 500, and 1000 VUs

Run k6 with the [observability Compose file](../../observability/compose.yml); no host installation is needed. The API Compose file creates the shared `m8-observability` network, so start the API stack first; the k6 container then connects to `m8-api:8080` using Compose DNS. Start local Grafana with `docker compose -f observability/compose.yml up -d --build lgtm`. Use an **isolated test stack** with a mail sink such as Mailpit. These scripts create QR and notification records. Enable API telemetry (`Observabilidad__Habilitada=true`) and check that Grafana receives the metrics before measuring.

## Run one workload at a time

With the API running, start with a single request per script from the repository root. For notifications, export the token and test recipient [below](#prepare-notification-contacts) first. A plain `docker compose up` does not start k6.

```bash
docker compose -f observability/compose.yml run --rm --no-deps k6 run --vus 1 --iterations 1 /scripts/qr.js
docker compose -f observability/compose.yml run --rm --no-deps \
  -e ACCESS_TOKEN -e RECIPIENT_ID -e RETRY_RECIPIENT_ID \
  k6 run --vus 1 --iterations 1 /scripts/notifications.js
```

The container uses the API's internal port `8080`; the host-published `API_PORT` is not used. To target a different API, add `-e BASE_URL=<test-url>` before the `k6` service name. Check for a **201** from QR and a **202** from notifications, then verify that the notification actually reached the test inbox.

Run each command separately at **50, 100, 500, and 1000** constant VUs. Change `VUS` between runs; each VU sends one request per iteration, then waits one second.

```bash
VUS=50
docker compose -f observability/compose.yml run --rm --no-deps k6 run --vus "$VUS" --duration 1m /scripts/qr.js
docker compose -f observability/compose.yml run --rm --no-deps \
  -e ACCESS_TOKEN -e RECIPIENT_ID -e RETRY_RECIPIENT_ID \
  k6 run --vus "$VUS" --duration 1m /scripts/notifications.js
```

QR uses a new trip ID on each request so VUs do not compete to replace the same QR. Use disposable Redis: expired QR token records are retained beyond the QR's 30-second validity.

## Read the results in Grafana

Use the [M8 dashboard](../../observability/m8-dashboard.json). For each workload and VU level, select a time range covering an exported baseline sample, the run, and the final metric export. For notifications, wait until the test recipients have no `PENDIENTE` notifications before taking the final sample or starting the next level. Keep other traffic out of the window.

| Panel | What the percentage counts |
| --- | --- |
| `QR generados correctamente` | `generado` divided by all finalized QR generations. The k6 check is **201 responses divided by all POSTs**, so it also includes requests rejected before generation or lost at the HTTP layer in its denominator. |
| `Notificaciones aceptadas` | `enviada` divided by all finalized notifications. Provider acceptance is not confirmed delivery; HTTP 202 only means the notification was registered. |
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

Run `docker compose -f observability/compose.yml config --quiet k6` to validate the service definition without starting containers.

With Node.js, run `node --experimental-vm-modules --test scripts/k6/smoke.test.mjs` to check the request and retry-selection logic with stubbed k6 APIs. This does not replace the single-request check against the test stack.
