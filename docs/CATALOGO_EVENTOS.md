# Catálogo de eventos que consume M8 (RNF-03, RNF-10)

M8 recibe los hitos de M5, M6, M7 y M9 **por dos caminos con el mismo formato** (esquema `EventoEntrada` del contrato, `docs/m8-openapi.yaml`):

1. **HTTP:** `POST /api/v1/eventos` con un JWT de rol `SERVICIO` → `202`.
2. **RabbitMQ:** publicando el mismo JSON en el exchange común.

> Esta es la propuesta de M8 para el consorcio. Los nombres de exchange y colas son configurables (sección `RabbitMQ` de `appsettings.json`), así que si el consorcio acuerda otros, se cambian sin tocar código.

## Topología

| Elemento | Nombre | Tipo | Quién lo declara |
|---|---|---|---|
| Exchange común de hitos | `movilidad.eventos` | `topic`, durable | Cualquiera (declaración idempotente). M8 lo declara al arrancar. |
| Cola de M8 | `m8.eventos` | `quorum`, durable, `x-delivery-limit = 5` | M8 |
| Bindings de M8 | `viaje.#`, `reserva.#`, `pago.#`, `reintegro.#`, `solicitud.#`, `busqueda.#`, `liquidacion.#` | — | M8 |
| Exchange de M6 | `m6.events` | `topic`, durable | M6 (Grupos 5 y 12). M8 lo declara igual por si arranca antes. |
| Binding de M8 en `m6.events` | `trip.#` | — | M8 |
| Exchange de errores | `m8.eventos.dlx` | `fanout`, durable | M8 |
| Cola de errores (DLQ) | `m8.eventos.dlq` | durable | M8 |

## Cómo publicar un evento

- **Cuerpo:** JSON UTF-8 con la forma de `EventoEntrada` (el mismo de `POST /api/v1/eventos`).
- **Propiedades:** `content_type = application/json`, `delivery_mode = 2` (persistente). `correlation_id` es opcional: si cumple el formato de `X-Request-Id`, M8 lo usa para correlacionar sus logs.
- **Routing key:** el `tipo` en minúsculas, con cada `_` reemplazado por `.` (lo calcula `ConsumidorEventosRabbitMq.ClaveDe`):

| `tipo` | Emite | Routing key | Identificadores obligatorios |
|---|---|---|---|
| `VIAJE_SOLICITADO` | M5 | `viaje.solicitado` | `solicitudId` o `viajeId` |
| `SOLICITUD_CANCELADA` | M5 | `solicitud.cancelada` | `solicitudId` |
| `BUSQUEDA_SIN_CONDUCTOR` | M5 | `busqueda.sin.conductor` | `solicitudId` |
| `VIAJE_ASIGNADO` | M5 | `viaje.asignado` | `viajeId` |
| `VIAJE_ARRIBO_CONDUCTOR` | M6 | `viaje.arribo.conductor` | `viajeId` |
| `VIAJE_INICIADO` | M6 | `viaje.iniciado` | `viajeId` |
| `VIAJE_CANCELADO` | M6 | `viaje.cancelado` | `viajeId` |
| `VIAJE_FINALIZADO` | M6 | `viaje.finalizado` | `viajeId` |
| `RESERVA_CREADA` | M9 | `reserva.creada` | `reservaId` (se registra, no genera aviso: ver abajo) |
| `RESERVA_MODIFICADA` | M9 | `reserva.modificada` | `reservaId` |
| `RESERVA_CONFIRMADA` | M9 | `reserva.confirmada` | `reservaId` |
| `RESERVA_RECORDATORIO` | M9 | `reserva.recordatorio` | `reservaId` |
| `RESERVA_ACTIVADA` | M9 | `reserva.activada` | `reservaId` |
| `RESERVA_CANCELADA` | M9 | `reserva.cancelada` | `reservaId` |
| `RESERVA_VENCIDA` | M9 | `reserva.vencida` | `reservaId` |
| `PAGO_CAPTURADO` | M7 | `pago.capturado` | `pagoId` y (`viajeId` o `reservaId`) |
| `PAGO_FALLIDO` | M7 | `pago.fallido` | `pagoId` y (`viajeId` o `reservaId`) |
| `REINTEGRO_REGISTRADO` | M7 | `reintegro.registrado` | `pagoId` y (`viajeId` o `reservaId`) |
| `LIQUIDACION_TRANSFERIDA` | M7 | `liquidacion.transferida` | `pagoId` (id de la transferencia) |

(M8 no depende de la routing key para decidir nada: lee el `tipo` del cuerpo. La clave solo sirve para enrutar.)

**Tipos sin aviso:** `Notificaciones:TiposSinAviso` (por defecto `RESERVA_CREADA`) lista los tipos que M8 registra pero no avisa. M9 confirma las reservas en forma automática y emite `RESERVA_CREADA` y `RESERVA_CONFIRMADA` casi juntos; avisar los dos sería un duplicado.

**Contactos:** M5, M6, M7 y M9 informaron que no tienen email ni teléfono de los usuarios; mandan solo `usuarioId` y `rol`. M8 usa el último contacto conocido de ese usuario y, si no hay, avisa por `PUSH` (que solo necesita el `usuarioId`). Consultar el contacto a M2 (clientes) y M3 (conductores) queda pendiente de que esos módulos habiliten el rol `SERVICIO` en sus consultas. M3 respondió que no lo habilita para esta entrega: implica cambiar su contrato y coordinarlo con el otro equipo de M3. Además, su `GET /conductores/{id_conductor}` usa un id entero, y el UUID que mandan M5, M6 y M7 podría ser el `sub` de Keycloak, sin búsqueda definida por ese UUID. Por eso M8 no convierte un id en el otro y a los conductores les avisa por `PUSH`.

### Eventos de M6 con su propio formato

M6 (Grupos 5 y 12) publica en su propio exchange `m6.events` (topic, durable) con su sobre `EventEnvelope`, en inglés, y routing keys `trip.created`, `trip.arrived`, `trip.started`, `trip.completed` y `trip.cancelled`. M8 enlaza su cola `m8.eventos` a `m6.events` con `trip.#` (configurable en `RabbitMQ:ExchangesExternos`). M8 los acepta por la misma cola: si el mensaje trae `eventType`, lo traduce `AdaptadorEventosM6` antes de la ingesta (misma idempotencia, por `eventId`).

| `eventType` de M6 | Se procesa como | Destinatarios |
|---|---|---|
| `TripCreated` | No genera aviso (la asignación la avisa M5 con `VIAJE_ASIGNADO`) | — |
| `DriverArrived` | `VIAJE_ARRIBO_CONDUCTOR` | `payload.clientId` (CLIENTE) y `payload.driverId` (CONDUCTOR) |
| `TripStarted` | `VIAJE_INICIADO` | ídem |
| `TripCompleted` | `VIAJE_FINALIZADO` | ídem |
| `TripCancelled` | `VIAJE_CANCELADO`, con `reason` traducido en `detalle.motivo` (`detail` no viaja por privacidad) | ídem |

`tripId` pasa a `viajeId` y `vehicleType` (`CAR`/`MOTORCYCLE`) a `detalle.tipoVehiculo` (`AUTO`/`MOTO`). Un `eventType` desconocido o un sobre sin `eventId`, `tripId` u `occurredAt` válidos va a la DLQ.

Ejemplo:

```json
{
  "eventoId": "7b1f2c3e-1111-4c4c-9a9a-0123456789ab",
  "tipo": "VIAJE_ASIGNADO",
  "origen": "M5",
  "ocurridoEn": "2026-11-18T15:00:00Z",
  "viajeId": "5f2a0000-2222-4c4c-9a9a-0123456789ab",
  "destinatarios": [
    { "usuarioId": "c1000000-3333-4c4c-9a9a-0123456789ab", "rol": "CLIENTE", "email": "cliente@ejemplo.com", "canalesPreferidos": ["EMAIL"] },
    { "usuarioId": "d2000000-4444-4c4c-9a9a-0123456789ab", "rol": "CONDUCTOR", "telefono": "+5493624000000" }
  ],
  "detalle": { "origen": "Av. Sarmiento 100", "destino": "Plaza 25 de Mayo", "tipoVehiculo": "AUTO" }
}
```

## Garantías que da M8

| Situación | Qué hace M8 |
|---|---|
| Mismo `eventoId` y mismo cuerpo (reintento, reentrega de RabbitMQ, o llegó por HTTP **y** por la cola) | Lo registra una sola vez y no duplica avisos. Por HTTP devuelve la respuesta original. En la cola, `ack`. |
| Mismo `eventoId` con otro cuerpo | HTTP `422`. En la cola va a la DLQ. |
| JSON inválido o que no cumple el contrato | HTTP `400`. En la cola va a la DLQ (reintentarlo no lo arreglaría). |
| Error transitorio de M8 (por ejemplo, su base caída) | En la cola se reencola tras 2 s; después de 5 entregas va a la DLQ. Nunca queda girando para siempre. |
| RabbitMQ caído | M8 sigue atendiendo HTTP y se reconecta solo (espera creciente hasta 30 s). |

La entrega de RabbitMQ es "al menos una vez"; la idempotencia la da la tabla `EventosRecibidos` de M8 (clave primaria `eventoId`).
