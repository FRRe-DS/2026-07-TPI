# Interfaz web de M8 (RNF-15)

Interfaz gráfica para todo el módulo M8 (Notificaciones, Documentos y Soporte). Es un cliente responsivo, sobrio y en blanco y negro, que se usa igual en una PC o en un celular. **No cambia el backend**: consume la misma API del contrato (`docs/m8-openapi.yaml`).

Rama: `feat/interfaz-web`.

## Cómo levantarla

Requisitos:
- Docker.
- El Keycloak de la cátedra corriendo en `localhost:8080` (repo `FRRe-DS/2026-TPI`, carpeta `keycloak`, `docker compose up -d`).
- En el `.env`, además de lo habitual:

| Variable | Qué es |
|---|---|
| `KEYCLOAK_CLIENT_SECRET` | Secreto del client `grupo-07` (perfil Operador) |
| `UI_SECRETO_CLIENTE` | Secreto del client `grupo-01` (perfil Pasajero) |
| `UI_SECRETO_CONDUCTOR` | Secreto del client `grupo-02` (perfil Conductor) |

Los tres secretos están publicados en `keycloak/realm-config/ds-2026-realm.json` del repo de la cátedra; igual no se versionan acá (RNF-06).

```powershell
docker compose -f docker-compose.yml -f docker-compose.web.yml up -d --build
```

Abrir **http://localhost:8090**.

## Arquitectura

```
Navegador ──► m8-web (nginx, :8090)
                ├─ /            archivos estáticos (HTML, CSS, JS sin build)
                ├─ /api/...  ──► m8-api:8080 (la API de siempre)
                └─ /auth/<perfil> ──► Keycloak de la cátedra (client_credentials)
```

- **Mismo origen.** Como la interfaz y la API salen por el mismo nginx, no hace falta CORS y la API no se modifica.
- **Los secretos no llegan al navegador.** El navegador pide `POST /auth/operador`, y nginx agrega `client_id` y `client_secret` desde variables de entorno antes de reenviar el pedido a Keycloak. El token vence a los 5 minutos y la interfaz pide otro sola, también si la API responde 401.
- **Sin dependencias.** Es JavaScript con módulos nativos del navegador, sin npm ni paso de build.
- **Seguridad del cliente.** Todo texto que viene de la API se inserta con `textContent` (nunca `innerHTML`), así que no hay XSS. nginx manda una CSP estricta (`default-src 'self'`, sin scripts ni estilos en línea), además de `X-Content-Type-Options` y `Referrer-Policy`.

### Perfiles de la demo

La cátedra no tiene usuarios finales con rol CLIENTE o CONDUCTOR, solo cuentas de servicio por grupo. Para la demo:

| Perfil | Client de Keycloak | Rol en M8 | Cómo se obtiene |
|---|---|---|---|
| Pasajero | `grupo-01` (M2) | `CLIENTE` | `docker-compose.web.yml` mapea `clientes-be` → `CLIENTE` |
| Conductor | `grupo-02` (M3) | `CONDUCTOR` | `docker-compose.web.yml` mapea `conductores-be` → `CONDUCTOR` |
| Operador | `grupo-07` (M8) | `SERVICIO` + `OPERADOR` | El mapeo de desarrollo que ya existía (`AUTH_ROL_EXTRA_GRUPO07`) |

Ese mapeo **solo se aplica con `docker-compose.web.yml`**. En producción, los roles de los usuarios finales los da M1.

### Con el Keycloak de M1 (usuarios reales)

El realm de M1 (`lucasbarbagallo/2026-TPI-M1`) tiene el mismo nombre y suma usuarios persona reales: `cliente1` (CLIENTE), `conductor1` (CONDUCTOR) y `operador1` (OPERADOR). Es el que usa M6 (Grupo 5) en modo Keycloak. Para entrar con esos usuarios, cada perfil se configura en el `.env` con el cuerpo completo del pedido de token:

```
AUTH_EMISOR=http://localhost:8081/realms/ds-2026-realm
AUTH_METADATA=http://host.docker.internal:8081/realms/ds-2026-realm/.well-known/openid-configuration
UI_KEYCLOAK_TOKEN_URL=http://host.docker.internal:8081/realms/ds-2026-realm/protocol/openid-connect/token
UI_KEYCLOAK_HOST=localhost:8081
UI_AUTH_CLIENTE=grant_type=password&client_id=grupo-07&client_secret=<secreto>&username=cliente1&password=<clave>
UI_AUTH_CONDUCTOR=grant_type=password&client_id=grupo-07&client_secret=<secreto>&username=conductor1&password=<clave>
UI_AUTH_OPERADOR=grant_type=password&client_id=grupo-07&client_secret=<secreto>&username=operador1&password=<clave>
```

(En el ejemplo, el Keycloak de M1 está en el puerto 8081, para convivir con el de la cátedra en el 8080.) El simulador no usa el token del operador: manda los eventos con un token de servicio (`/auth/servicio`, por defecto `grupo-07` con client credentials, que tiene SERVICIO), igual que M5, M6 y M7. Se puede cambiar con `UI_AUTH_SERVICIO`.

## Qué hace cada perfil

| Perfil | Sección | Endpoints | Requerimiento |
|---|---|---|---|
| Pasajero | **Viaje**: estado del viaje (línea de tiempo) y QR de abordaje con cuenta regresiva | `GET /viajes/{id}/historial`, `POST /viajes/{id}/qr` | RF-8.3, CQRS |
| Pasajero | **Comprobantes**: lista, descarga del PDF y reenvío por email, push o SMS | `GET /comprobantes`, `GET /comprobantes/{id}/pdf`, `POST /comprobantes/{id}/reenvios` | RF-8.4, RF-8.5 |
| Pasajero y Conductor | **Ayuda**: abrir un reclamo sobre un viaje, reserva o pago y seguir su historial | `POST /tickets`, `GET /tickets`, `GET /tickets/{id}/historial` | RF-8.7 |
| Operador | **Avisos**: notificaciones con filtros, detalle con intentos de entrega, reintento de las fallidas y aviso manual | `GET /notificaciones`, `GET /notificaciones/{id}/intentos`, `POST /notificaciones/{id}/reintentos`, `POST /notificaciones` | RF-8.1, 8.2, 8.6 |
| Operador | **Soporte**: métricas y atención de tickets (tomar, resolver, cerrar, reabrir) | `GET /tickets/metricas`, `PATCH /tickets/{id}` | RF-8.7 |
| Operador | **Comprobantes**: todos, filtrables por cliente o viaje | `GET /comprobantes` | RF-8.4 |
| Operador | **Simulador**: manda los eventos que mandarían M5, M6 y M7 (un viaje completo con un clic) | `POST /eventos` | RF-8.1, RF-8.8 |

El simulador permite hacer la demo aunque los otros módulos no estén levantados. Los eventos usan el mismo formato `EventoEntrada` del contrato, con el pasajero y el conductor demo como destinatarios. Con un email cargado, los avisos llegan a Mailpit (http://localhost:8025); sin email, salen por push.

## Cómo cubre RNF-15

RNF-15 pide un "cliente responsivo con estados claros de espera, confirmación, rechazo, cancelación, error y recuperación".

| Estado | Cómo se ve |
|---|---|
| **Responsivo** | En la PC, las pestañas van arriba. En el celular pasan a una barra inferior, las grillas quedan en una columna y cada renglón de las listas se reacomoda en dos líneas. |
| **Espera** | Esqueletos animados mientras cargan las listas. Los botones muestran un girador y "Procesando…" y se deshabilitan, así no se pueden pulsar dos veces. La cuenta regresiva del QR. Los comprobantes que se están generando aparecen como "Generándose…". |
| **Confirmación** | Mensajes verdes ("Recibimos tu reclamo", "QR listo", "Reintento en curso"). Las acciones que cambian algo, como reintentar un envío, piden confirmar. |
| **Rechazo** | Los `400/403/409/422` de M8 (`application/problem+json`) se muestran con su título y su detalle, por ejemplo "La notificación no se puede reintentar" o "El QR ya fue usado". Los formularios también validan antes de enviar (UUID, campos obligatorios) y marcan en rojo el campo con problemas. |
| **Cancelación** | Todos los formularios y diálogos tienen "Cancelar" y se cierran con Escape o tocando afuera. Los tickets muestran los estados "Cerrado" y "Reabrir". Los viajes cancelados se ven en la línea de tiempo y en los avisos. |
| **Error** | Si se corta la conexión o M8 tarda más de 15 s, aparece un mensaje claro ("Sin conexión", "El servidor tardó demasiado") en lugar de quedarse colgado (RNF-13). |
| **Recuperación** | Cada error de carga tiene un botón "Reintentar". Las operaciones que crean algo mandan `Idempotency-Key`, y la clave se reutiliza si el usuario reintenta, así que un reintento después de un corte no duplica el ticket, el QR ni el reenvío (RNF-09). El token vencido se renueva solo, y al recargar la página se recupera el perfil. |

## Cómo se probó

Se probó contra el M8 real (API, Postgres, RabbitMQ, Redis y Mailpit en Docker, con el Keycloak de la cátedra), en Chrome sin interfaz y con Playwright, a 1280 px y a 390 px de ancho. El recorrido fue:

1. El operador simula un viaje completo.
2. Revisa los avisos y su detalle.
3. El pasajero ve la línea de tiempo del viaje, genera el QR, descarga el PDF del comprobante, lo reenvía y abre un reclamo.
4. El conductor entra a Ayuda.
5. El operador toma el reclamo y lo resuelve.

No aparecieron errores de consola, de la CSP ni respuestas HTTP 4xx o 5xx.
