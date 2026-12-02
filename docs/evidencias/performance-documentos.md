# Reporte de Performance — Submódulo de Documentos (RNF-16)

- **Fecha UTC:** 2026-12-02T02:16:48Z
- **Target API:** `http://host.docker.internal:8088` (Docker Compose en Linux `mcr.microsoft.com/dotnet/aspnet:8.0`)
- **Perfil de carga:** 20 workers concurrentes (`asyncio`) durante 15 s por endpoint (con warm-up previo).
- **Observabilidad:** `m8-api` conectado a la red `m8-observability` con OTLP habilitado (sí) + muestreador `observability/sampler.py` (11 muestras).

## 1. Latencias, throughput y tasa de errores HTTP

| Escenario | Endpoint | Requests | Req/s | Avg (ms) | p50 (ms) | p95 (ms) | p99 (ms) | Max (ms) | Tasa 5xx | Errores totales |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Generar QR | `POST /api/v1/viajes/{id}/qr` | 7272 | 483.1 | 32.77 | 47.45 | 56.68 | 62.92 | 96.16 | 0.00% (0) | 0.00% (0) |
| Validar QR | `POST /api/v1/qr/validaciones` | 3745 | 248.8 | 31.52 | 46.55 | 53.84 | 57.48 | 79.74 | 0.00% (0) | 0.00% (0) |
| Descargar PDF | `GET /api/v1/comprobantes/{id}/pdf` | 9738 | 647.9 | 24.65 | 23.46 | 38.98 | 47.61 | 92.61 | 0.00% (0) | 0.00% (0) |

## 2. Consumo de CPU y RAM durante la carga (`observability/sampler.py`)

| Servicio | Muestras | CPU promedio (%) | CPU pico (%) | RAM promedio (MiB) | RAM pico (MiB) |
| --- | ---: | ---: | ---: | ---: | ---: |
| `m8-api` | 11 | 322.86% | 485.36% | 343.1 | 371.5 |
| `mailpit` | 11 | 0.49% | 5.18% | 35.4 | 37.4 |
| `postgres` | 11 | 20.06% | 55.03% | 35.1 | 51.0 |
| `rabbitmq` | 11 | 20.07% | 137.66% | 140.8 | 168.8 |
| `redis` | 11 | 14.93% | 33.17% | 24.4 | 32.1 |

## 3. Observaciones

- `POST /api/v1/viajes/{id}/qr` y `POST /api/v1/qr/validaciones` operan contra **Redis real** con claves de idempotencia y `viajeId` únicos por iteración.
- `GET /api/v1/comprobantes/{id}/pdf` renderiza el documento al vuelo con **QuestPDF 2026.9.1** dentro de Linux (`aspnet:8.0`) verificando firma `%PDF-` en cada respuesta.
- Las métricas de aplicación (`m8.qr.*`, `m8.comprobantes.*`, latencias HTTP) y de contenedores (`m8.container.cpu.percent`, `m8.container.memory`) se exportan por OTLP para su visualización en Grafana (`observability/m8-dashboard.json`).
