# Submódulo de Documentos (M8 — TP3)

Documentación técnica y guía operativa del submódulo de **Documentos** del Módulo 8 (`RF-8.3`, `RF-8.4`, `RF-8.5`, `RF-8.8`), alineado al contrato [`docs/m8-openapi.yaml`](m8-openapi.yaml).

- **Código fuente:** `src/M8.Notificaciones.Api/Features/Documentos/`
- **Pruebas:** `tests/M8.Notificaciones.Tests/Documentos/` y `tests/M8.Notificaciones.Tests/Observability/PrivacidadTests.cs`
- **Scripts de verificación y carga:** [`scripts/verificar-documentos.py`](../scripts/verificar-documentos.py) y [`scripts/carga-documentos.py`](../scripts/carga-documentos.py)
- **Evidencias:** [`docs/evidencias/verificar-documentos-salida.txt`](evidencias/verificar-documentos-salida.txt) y [`docs/evidencias/performance-documentos.md`](evidencias/performance-documentos.md)

---

## 1. Endpoints y contrato

Todos los endpoints exigen JWT válido (`RNF-12`), rechazan propiedades desconocidas (`additionalProperties: false`) y devuelven errores en formato `application/problem+json` (`RNF-03`).

| Operación | Método y ruta | Roles | Ownership (`sub`) | `Idempotency-Key` | Respuesta exitosa |
|---|---|---|---|---|---|
| Generar QR (RF-8.3) | `POST /api/v1/viajes/{viajeId}/qr` | `CLIENTE`, `SERVICIO` | Si es `CLIENTE`, `sub == clienteId` (`403`) | Sí (ámbito `qr.generar:{sub}`) | `201 Created` (`Cache-Control: no-store`) |
| Validar QR (RF-8.3) | `POST /api/v1/qr/validaciones` | `SERVICIO` | — | Sí (ámbito `qr.validar:{sub}`) | `200 OK` |
| Listar comprobantes (RF-8.4) | `GET /api/v1/comprobantes` | `CLIENTE`, `OPERADOR` | `CLIENTE` solo ve los suyos (`clienteId` en query → `403`) | No | `200 OK` (`Pagina<ComprobanteResponse>`) |
| Ver comprobante (RF-8.4) | `GET /api/v1/comprobantes/{comprobanteId}` | `CLIENTE`, `OPERADOR` | `CLIENTE` solo los propios (`403`) | No | `200 OK` |
| Descargar PDF (RF-8.4) | `GET /api/v1/comprobantes/{comprobanteId}/pdf` | `CLIENTE`, `OPERADOR` | `CLIENTE` solo los propios (`403`) | No | `200 OK` `application/pdf` (`Cache-Control: no-store`) |
| Reenviar comprobante (RF-8.5) | `POST /api/v1/comprobantes/{comprobanteId}/reenvios` | `CLIENTE`, `OPERADOR` | `CLIENTE` solo los propios (`403`) | Sí (ámbito `comprobantes.reenviar:{sub}`) | `202 Accepted` + header `Location` |

---

## 2. Ciclo de vida del QR en Redis (`RF-8.3`)

Implementación: `QrService` (`src/M8.Notificaciones.Api/Features/Documentos/Services/QrServices.cs`).

### Estructura en Redis
- **`qr:token:{sha256}`**: guarda el registro JSON (`QrId`, `ViajeId`, `Estado`, `ExpiraEn`, `UsadoEn`) con un TTL de **24 horas** (`TtlRegistro`), lo que permite distinguir entre un token inexistente (`404`), usado/reemplazado (`409`) o expirado (`422`).
- **`qr:viaje:{viajeId}`**: almacena el hash SHA-256 del QR vigente para ese viaje con un TTL igual a la validez solicitada (acotada entre `30` y `3600` segundos, por defecto `600`).
- El **token en claro nunca se persiste en Redis** ni se exporta en logs ni trazas (`RNF-19`): solo se guarda su hash SHA-256.

### Flujo y control de concurrencia (`RNF-08`)
1. **Generación y reemplazo atómico (`GenerarAsync`)**:
   - Dentro de una transacción optimista en Redis (`Condition.StringEqual` / `Condition.KeyNotExists`), si el viaje ya tenía un QR `Vigente`, lo marca `Reemplazado` y registra el nuevo hash como vigente de forma atómica (hasta `5` reintentos; si se agotan, responde `409 /errores/conflicto-de-concurrencia`).
   - Genera la imagen PNG con `QRCoder` y la devuelve en **base64 puro** (sin prefijo `data:image/png;base64,`) con header `Cache-Control: no-store`.
2. **Validación de un solo uso (`ConsumirAsync`)**:
   - Verifica existencia (`404`), viaje coincidente (`422 /errores/qr-viaje-no-coincide`), estado (`409 /errores/qr-usado` o `409 /errores/qr-reemplazado`) y vigencia (`422 /errores/qr-expirado`).
   - Ejecuta una transacción condicionada al JSON exacto leído para pasar de `Vigente` a `Usado` y eliminar `qr:viaje:{viajeId}`.
   - Si dos validaciones compiten en paralelo, exactamente **una** obtiene `200 OK`; la perdedora relee Redis para distinguir con precisión `YaUsado` de `Reemplazado` y responde `409`.

---

## 3. Generación asíncrona de Comprobantes PDF (`RF-8.4`, `RF-8.8`)

Implementación: `FabricaComprobantes`, `ServicioComprobantes`, `ProcesadorComprobantes` y `ComprobantePdfService`.

1. **Creación atómica desde eventos (`RNF-05`, `RNF-09`)**:
   - Al ingresar un evento por `POST /api/v1/eventos` o por RabbitMQ (`exchange movilidad.eventos`, cola `m8.eventos`), `IngestaEventos` invoca a `FabricaComprobantes.DesdeEvento(...)` **en el mismo `SaveChangesAsync`** que persiste `EventoRecibido`, `ContactosDestinatarios` y `Notificaciones`.
   - Mapeo de motivos:
     - `PAGO_CAPTURADO` → `MotivoComprobante.PAGO` (con `PagoId` e `Importe`).
     - `REINTEGRO_REGISTRADO` → `MotivoComprobante.REINTEGRO`.
     - `VIAJE_FINALIZADO` → `MotivoComprobante.FINALIZACION_VIAJE` (solo si todavía no existe ningún comprobante para ese `ViajeId`).
   - La tabla `Comprobantes` tiene índice único sobre `EventoId`, evitando duplicados ante reintentos HTTP o entregas repetidas de RabbitMQ.
2. **Procesamiento en segundo plano (`RNF-13`)**:
   - `ProcesadorComprobantes` (`BackgroundService`, controlado por `Documentos:Generacion:Habilitado`) sondea lotes de comprobantes en estado `PENDIENTE` (cada `1000 ms`, lote de `20`).
   - `ServicioComprobantes` fija `EmitidoEn` (UTC) y `UrlPdf` (`/api/v1/comprobantes/{id}/pdf`), valida la generación del binario PDF con **QuestPDF 2026.9.1** y actualiza el estado a `GENERADO` usando concurrencia optimista (`Version` como `IsConcurrencyToken()`).
   - Ante fallos transitorios reintenta hasta `MaxIntentos` (default `3`); si se agotan, marca el comprobante en `ERROR` sin bloquear HTTP ni el consumidor de RabbitMQ.
3. **Consulta y descarga**:
   - `GET /api/v1/comprobantes` pagina con `page >= 0` (default `0`) y `size` en `1..100` (default `20`), ordenado por `CreadoEn DESC, Id ASC`.
   - `GET /api/v1/comprobantes/{id}/pdf` exige estado `GENERADO` (si no, `409 /errores/comprobante-no-generado`), genera el PDF con cultura `es-AR` y fechas en UTC, y responde `application/pdf` con `Cache-Control: no-store`.

---

## 4. Reenvío privado de Comprobantes (`RF-8.5`, `RNF-19`)

- `POST /api/v1/comprobantes/{comprobanteId}/reenvios` acepta únicamente `{ "canal": "EMAIL" | "SMS" | "PUSH" }`. No recibe direcciones de correo ni teléfonos en el request.
- Valida existencia (`404`), titularidad (`403`) y que el comprobante esté en estado `GENERADO` (`409 /errores/comprobante-no-generado`).
- Resuelve el contacto del cliente únicamente desde `ContactosDestinatarios` (poblado por eventos previos, `RNF-05`), crea una `Notificacion` con `Origen = OrigenNotificacion.REENVIO` y cuerpo `"Tu comprobante está disponible en: /api/v1/comprobantes/{id}/pdf"` (sin PII), y responde `202 Accepted` con `Location: /api/v1/notificaciones/{notificacionId}` y `NotificacionResponse` (sin exponer el contacto).
- El envío real por SMTP (Mailpit en Docker) lo procesa `DespachadorNotificaciones` de forma asíncrona con header `X-M8-Notificacion-Id`.

---

## 5. Decisiones técnicas clave

- **Renderizado PDF al vuelo (stateless):** `GET /api/v1/comprobantes/{id}/pdf` renderiza el PDF directamente con QuestPDF 2026.9.1 a partir de la entidad persistida en PostgreSQL en lugar de guardar `bytea` en base de datos. Esto simplifica la arquitectura y el almacenamiento, y bajo carga en Linux (`aspnet:8.0`) sostuvo **647.9 req/s** con **p95 = 38.98 ms** y **0% de 5xx** (ver [`performance-documentos.md`](evidencias/performance-documentos.md)).
- **Secuencia `VIAJE_FINALIZADO` → `PAGO_CAPTURADO`:** si primero llega `VIAJE_FINALIZADO` se emite un comprobante `FINALIZACION_VIAJE`, y cuando luego llega `PAGO_CAPTURADO` se emite el comprobante `PAGO` que incorpora `pagoId` e importe final; en sentido inverso, `VIAJE_FINALIZADO` no duplica si el viaje ya tiene comprobante.
- **Idempotencia por `sub` (`RNF-09`):** los 3 `POST` de Documentos aíslan las claves de idempotencia con `User.Sub() ?? User.Actor()` para evitar colisiones entre clientes distintos que comparten el mismo `azp`.
- **Observabilidad y privacidad (`RNF-14`, `RNF-19`):** se instrumentaron las trazas `m8.qr.generar`, `m8.qr.validar` y `m8.comprobante.generar`, junto con los contadores `m8.qr.finalizados`, `m8.qr.validaciones` (desglosado por `resultado`) y `m8.comprobantes.finalizados`, visibles en el dashboard [`observability/m8-dashboard.json`](../observability/m8-dashboard.json). `PrivacidadTests` verifica que ni tokens QR ni contactos de reenvío aparezcan en logs ni en exportaciones OTLP.

---

## 6. Guía operativa: levantar y ejecutar pruebas

### 6.1 Levantar el entorno con Docker Compose
```bash
cp .env.example .env   # completar POSTGRES_PASSWORD, RABBITMQ_USER y RABBITMQ_PASSWORD
docker compose up --build -d
```

Servicios disponibles:
- API M8 / Swagger: <http://localhost:8088> (salud en <http://localhost:8088/health>)
- Mailpit (bandeja SMTP de pruebas): <http://localhost:8025>
- RabbitMQ Management: <http://localhost:15672>

### 6.2 Pruebas unitarias y de API en memoria (sin infraestructura externa)
Usan un doble en memoria para `IQrService` y base SQLite/InMemory en `ApiDePrueba`:

```bash
dotnet test M8.Notificaciones.sln --filter "FullyQualifiedName~Documentos|FullyQualifiedName~Privacidad"
```

Para correr toda la suite unitaria y de API del repositorio:
```bash
dotnet test M8.Notificaciones.sln
```

### 6.3 Pruebas de integración real (Redis, PostgreSQL y RabbitMQ)
Los tests `[InfraFact]` en `DocumentosInfraestructuraRealTests` verifican concurrencia real de QR en Redis (`1 × 200` y `N-1 × 409`), reemplazo atómico, TTL real, migración limpia de `Comprobantes` y consumo de `pago.capturado` por RabbitMQ. Con Docker Compose levantado:

```powershell
$env:M8_TEST_POSTGRES = "Host=localhost;Port=5433;Database=postgres;Username=postgres;Password=<tu_password>"
$env:M8_TEST_RABBITMQ = "amqp://<usuario>:<clave>@localhost:5672"
$env:M8_TEST_REDIS    = "localhost:6379"
dotnet test M8.Notificaciones.sln --filter "FullyQualifiedName~DocumentosInfraestructuraRealTests"
```

### 6.4 Verificación End-to-End en Docker (`QuestPDF` en Linux + Mailpit)
Ejecuta el flujo completo: salud → protección 401 → generar QR → reintento idempotente → validar (`200`) → revalidar (`409`) → publicar `PAGO_CAPTURADO` en RabbitMQ → esperar `GENERADO` → listar/ver/descargar verificando `%PDF-` y `%%EOF` → reenviar por `EMAIL` (`202`) → comprobar llegada en Mailpit.

- **Con Python 3 y Keycloak local** (`KEYCLOAK_CLIENT_SECRET` en `.env`):
  ```bash
  python3 scripts/verificar-documentos.py
  ```
- **Sin Python ni Keycloak local (usando `python:3.12-alpine` y emisor OIDC/JWKS efímero RS256):**
  ```powershell
  docker run --rm -p 8080:8080 --add-host=host.docker.internal:host-gateway -v "${PWD}:/work" -w /work python:3.12-alpine sh -c "apk add --no-cache openssl >/dev/null && python3 scripts/verificar-documentos.py --oidc-efimero --base-url http://host.docker.internal:8088 --rabbit-url http://host.docker.internal:15672 --mailpit-url http://host.docker.internal:8025"
  ```
  *(Nota: si se repite con `--oidc-efimero` dentro de los 5 minutos, ejecutar antes `docker compose restart m8-api` para limpiar la caché JWKS de la corrida efímera previa.)*

Evidencia registrada: [`docs/evidencias/verificar-documentos-salida.txt`](evidencias/verificar-documentos-salida.txt).

### 6.5 Prueba de carga y performance (`RNF-16`)
Con `m8-api` conectado a la red `m8-observability` (`Observabilidad__Habilitada=true`) y el stack de observabilidad activo (ver [`observability/README.md`](../observability/README.md)):

- **Con Python 3 y Keycloak local:**
  ```bash
  python3 scripts/carga-documentos.py --concurrencia 20 --duracion 15 --otlp-http-url http://127.0.0.1:4318 --salida-md docs/evidencias/performance-documentos.md
  ```
- **Con `python:3.12-alpine` + OIDC efímero + muestreo Docker (`observability/sampler.py`):**
  ```powershell
  docker run --rm -p 8080:8080 --add-host=host.docker.internal:host-gateway -v "${PWD}:/work" -v "/var/run/docker.sock:/var/run/docker.sock:ro" -w /work python:3.12-alpine sh -c "apk add --no-cache openssl docker-cli >/dev/null && python3 scripts/carga-documentos.py --oidc-efimero --base-url http://host.docker.internal:8088 --rabbit-url http://host.docker.internal:15672 --otlp-http-url http://host.docker.internal:4318 --concurrencia 20 --duracion 15 --salida-md docs/evidencias/performance-documentos.md"
  ```

Evidencia registrada: [`docs/evidencias/performance-documentos.md`](evidencias/performance-documentos.md).
