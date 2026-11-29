import assert from "node:assert/strict";
import { generateKeyPairSync, randomUUID, sign } from "node:crypto";
import { createServer } from "node:http";
import { setTimeout as delay } from "node:timers/promises";

const issuer = "http://e2e:8090";
const apiUrl = "http://m8:8080";
const rabbitUrl = "http://rabbitmq:15672/api";
const mailpitUrl = "http://mailpit:8025/api/v1";

async function request(url, { headers, body, status = 200 } = {}) {
  const response = await fetch(url, {
    headers: body === undefined ? headers : { ...headers, "content-type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
    method: body === undefined ? "GET" : "POST",
    signal: AbortSignal.timeout(4_000),
  });
  assert.equal(response.status, status, `${new URL(url).pathname}: unexpected HTTP status`);
  const text = await response.text();
  return response.headers.get("content-type")?.includes("json") ? JSON.parse(text) : text;
}

async function eventually(label, probe, timeoutMs = 45_000) {
  const deadline = performance.now() + timeoutMs;
  let lastError;
  do {
    try {
      return await probe();
    } catch (error) {
      lastError = error;
    }
    await delay(400);
  } while (performance.now() < deadline);
  throw new Error(`${label}: ${lastError?.message}`, { cause: lastError });
}

async function startIdentity() {
  const { privateKey, publicKey } = generateKeyPairSync("rsa", { modulusLength: 2048 });
  const kid = "m8-e2e";
  const jwks = { keys: [{ ...publicKey.export({ format: "jwk" }), kid, alg: "RS256", use: "sig" }] };
  const documents = new Map([
    ["/.well-known/openid-configuration", { issuer, jwks_uri: `${issuer}/jwks` }],
    ["/jwks", jwks],
  ]);
  const server = createServer((req, res) => {
    const document = documents.get(req.url);
    res.writeHead(document ? 200 : 404, { "content-type": "application/json" });
    res.end(JSON.stringify(document ?? {}));
  });
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(8090, "0.0.0.0", resolve);
  });

  function token(roles) {
    const now = Math.floor(Date.now() / 1000);
    const claims = {
      iss: issuer, aud: "m8-e2e", sub: randomUUID(), azp: "m8-e2e",
      iat: now, nbf: now - 1, exp: now + 300, realm_access: { roles },
    };
    const signingInput = [{ alg: "RS256", typ: "JWT", kid }, claims]
      .map((value) => Buffer.from(JSON.stringify(value)).toString("base64url")).join(".");
    return `${signingInput}.${sign("RSA-SHA256", Buffer.from(signingInput), privateKey).toString("base64url")}`;
  }
  return { server, token };
}

async function verifyQr(api) {
  const trip = randomUUID();
  const { token } = await api(`/api/v1/viajes/${trip}/qr`, {
    body: { clienteId: randomUUID(), validezSegundos: 600 }, status: 201,
  });
  assert.ok(typeof token === "string" && token.length > 0, "QR issuance returned no token");
  const body = { token, viajeId: trip };
  await api("/api/v1/qr/validaciones", { body });
  const problem = await api("/api/v1/qr/validaciones", { body, status: 409 });
  assert.equal(problem.type, "/errores/qr-usado", "QR replay must be rejected as already used");
}

async function verifyNotification(api) {
  const trip = randomUUID();
  const customer = randomUUID();
  const eventId = randomUUID();
  const email = `m8-e2e-${trip}@example.test`;
  const body = JSON.stringify({
    eventoId: eventId, tipo: "VIAJE_ASIGNADO", origen: "M5",
    ocurridoEn: new Date().toISOString(), viajeId: trip, reservaId: null, pagoId: null,
    destinatarios: [{ usuarioId: customer, rol: "CLIENTE", email, telefono: null, canalesPreferidos: ["EMAIL"] }],
    detalle: {
      origen: "E2E origin", destino: "E2E destination", fechaProgramada: null, zonaHoraria: null,
      tipoVehiculo: "AUTO", motivo: null, importe: null, conductorId: randomUUID(),
    },
  });
  const rabbitAuth = Buffer.from(`${process.env.RABBITMQ_USER}:${process.env.RABBITMQ_PASSWORD}`).toString("base64");
  const rabbit = (path, payload) => request(`${rabbitUrl}${path}`, {
    headers: { authorization: `Basic ${rabbitAuth}` }, body: payload,
  });
  const queue = () => rabbit("/queues/%2F/m8.eventos");
  const deadLetters = () => rabbit("/queues/%2F/m8.eventos.dlq");
  const initial = await eventually("RabbitMQ consumer became ready", async () => {
    const info = await queue();
    assert.ok(info.consumers > 0, "queue has no consumer");
    assert.equal(info.messages, 0, "test queue was not empty before publishing");
    assert.equal((await deadLetters()).messages, 0, "test DLQ was not empty before publishing");
    return info.message_stats?.ack ?? 0;
  });

  for (let i = 0; i < 2; i += 1) {
    const result = await rabbit("/exchanges/%2F/movilidad.eventos/publish", {
      properties: { delivery_mode: 2, content_type: "application/json" },
      routing_key: "viaje.asignado", payload: body, payload_encoding: "string",
    });
    assert.equal(result.routed, true, `RabbitMQ did not route delivery ${i + 1}`);
  }

  await eventually("Both identical deliveries were acknowledged", async () => {
    const info = await queue();
    assert.equal(info.message_stats?.ack ?? 0, initial + 2, "expected two more RabbitMQ acknowledgements");
    assert.equal(info.messages_ready, 0, "messages remain queued");
    assert.equal(info.messages_unacknowledged, 0, "messages remain in flight");
    assert.equal((await deadLetters()).messages, 0, "a delivery reached the dead-letter queue");
  });

  const tracking = `/api/v1/notificaciones?referenciaId=${trip}`;
  const notification = await eventually("Exactly one M8 notification was sent", async () => {
    const page = await api(tracking);
    assert.equal(page.totalElementos, 1, "M8 notification count for the trip");
    const [item] = page.items;
    assert.equal(item.estado, "ENVIADA", "notification state");
    assert.equal(item.intentos, 1, "notification delivery attempts");
    assert.ok(item.enviadoEn, "M8 has not recorded a delivery timestamp");
    return item;
  });
  assert.equal(notification.eventoId, eventId);
  assert.equal(notification.destinatarioId, customer);
  assert.equal(notification.referencia?.id, trip);
  assert.equal(notification.canal, "EMAIL");
  const id = notification.notificacionId;
  assert.ok(id, "M8 response has no notification ID");
  const attempts = await api(`/api/v1/notificaciones/${id}/intentos`);
  assert.equal(attempts.totalElementos, 1);
  assert.equal(attempts.items[0].resultado, "EXITO");
  assert.equal(attempts.items[0].canal, "EMAIL");

  const recipientMail = async () => {
    const page = await request(`${mailpitUrl}/messages`);
    return page.messages.filter((mail) => mail.To.some((recipient) => recipient.Address === email));
  };
  const [mail] = await eventually("Exactly one message appeared in Mailpit", async () => {
    const messages = await recipientMail();
    assert.equal(messages.length, 1, "Mailpit message count for the recipient");
    return messages;
  });
  const headers = await request(`${mailpitUrl}/message/${encodeURIComponent(mail.ID)}/headers`);
  const trackingHeader = Object.entries(headers).find(([name]) => name.toLowerCase() === "x-m8-notificacion-id");
  assert.deepEqual(trackingHeader?.[1], [id], "SMTP message does not match the tracked notification");

  // Cover at least three subsequent sender polls (the default interval is one second).
  for (let i = 0; i < 3; i += 1) {
    await delay(1_000);
    assert.equal((await api(tracking)).totalElementos, 1, "M8 logged a delayed duplicate");
    assert.equal((await recipientMail()).length, 1, "Mailpit received a delayed duplicate");
  }
}

const { server, token } = await startIdentity();
try {
  await eventually("M8 became healthy", () => request(`${apiUrl}/health`), 90_000);
  const authorization = `Bearer ${token(["CLIENTE", "OPERADOR", "SERVICIO"])}`;
  const api = (path, options) => request(`${apiUrl}${path}`, { ...options, headers: { authorization } });

  for (const [label, check] of [["QR single use", verifyQr], ["Duplicate assignment notification", verifyNotification]]) {
    try {
      await check(api);
      console.log(`PASS: ${label}`);
    } catch (error) {
      console.error(`FAIL: ${label}: ${error.message}`);
      process.exitCode = 1;
    }
  }
} finally {
  server.close();
}
