#!/usr/bin/env python3
"""
Verificación End-to-End del submódulo de Documentos (QR, Comprobantes PDF y Reenvío)
contra Docker Compose (RNF-04, RNF-07).

Flujo verificado:
  1. Salud de M8 y verificación de seguridad (401 sin token).
  2. QR (RF-8.3):
     - POST /api/v1/viajes/{viajeId}/qr -> 201 (Cache-Control: no-store, PNG base64 puro)
     - Reintento idempotente con igual Idempotency-Key -> 201 con mismo qrId y token
     - POST /api/v1/qr/validaciones -> 200
     - Revalidación del mismo QR -> 409 (/errores/qr-usado)
  3. Comprobantes PDF en Linux con QuestPDF y Reenvío privado (RF-8.4, RF-8.5, RF-8.8):
     - Publicar PAGO_CAPTURADO en RabbitMQ (exchange movilidad.eventos, routing key pago.capturado)
     - Esperar a que el comprobante pase a estado GENERADO en segundo plano
     - Listar (GET /api/v1/comprobantes) y consultar detalle (GET /api/v1/comprobantes/{id})
     - Descargar PDF (GET /api/v1/comprobantes/{id}/pdf) verificando cabecera %PDF- y %%EOF
     - Reenviar por EMAIL (POST /api/v1/comprobantes/{id}/reenvios -> 202 Accepted)
     - Comprobar llegada del correo de reenvío en Mailpit (http://localhost:8025)

Autenticación soportada:
  - Keycloak (por defecto si KEYCLOAK_CLIENT_SECRET está en .env o --client-secret)
  - Token ya emitido (--token)
  - Emisor OIDC/JWKS efímero integrado (--oidc-efimero) para entornos sin Keycloak local
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from typing import Any


class ErrorVerificacion(RuntimeError):
    """Error lanzado cuando una aserción E2E no se cumple."""


def cargar_env(ruta_env: Path) -> dict[str, str]:
    valores: dict[str, str] = {}
    if not ruta_env.exists():
        return valores
    for linea in ruta_env.read_text(encoding="utf-8").splitlines():
        linea = linea.strip()
        if not linea or linea.startswith("#") or "=" not in linea:
            continue
        clave, valor = linea.split("=", 1)
        valores[clave.strip()] = valor.strip().strip('"').strip("'")
    return valores


def b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def http_request(
    method: str,
    url: str,
    *,
    headers: dict[str, str] | None = None,
    body: bytes | None = None,
    timeout: float = 10.0,
) -> tuple[int, dict[str, str], bytes]:
    req_headers = dict(headers or {})
    req = urllib.request.Request(url, data=body, headers=req_headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            resp_headers = {k.lower(): v for k, v in resp.headers.items()}
            return resp.status, resp_headers, resp.read()
    except urllib.error.HTTPError as err:
        resp_headers = {k.lower(): v for k, v in err.headers.items()} if err.headers else {}
        return err.code, resp_headers, err.read()


def http_json(
    method: str,
    url: str,
    *,
    headers: dict[str, str] | None = None,
    payload: Any = None,
    timeout: float = 10.0,
) -> tuple[int, dict[str, str], Any]:
    req_headers = dict(headers or {})
    raw_body: bytes | None = None
    if payload is not None:
        raw_body = json.dumps(payload).encode("utf-8")
        req_headers.setdefault("Content-Type", "application/json")
    status, resp_headers, raw = http_request(
        method, url, headers=req_headers, body=raw_body, timeout=timeout
    )
    if not raw:
        return status, resp_headers, None
    try:
        return status, resp_headers, json.loads(raw.decode("utf-8"))
    except Exception:
        return status, resp_headers, raw.decode("utf-8", errors="replace")


def exigir(condicion: bool, mensaje: str) -> None:
    if not condicion:
        raise ErrorVerificacion(mensaje)


def esperar(descripcion: str, funcion, timeout_s: float = 30.0, intervalo_s: float = 0.5):
    limite = time.monotonic() + timeout_s
    ultimo_error: Exception | None = None
    while time.monotonic() < limite:
        try:
            return funcion()
        except Exception as exc:  # noqa: BLE001
            ultimo_error = exc
            time.sleep(intervalo_s)
    raise ErrorVerificacion(f"Timeout esperando '{descripcion}': {ultimo_error}")


class EmisorOidcEfimero:
    """Servidor OIDC/JWKS mínimo con clave RSA-2048 efímera usando OpenSSL."""

    def __init__(self, puerto: int, emisor: str, jwks_host: str) -> None:
        self.puerto = puerto
        self.emisor = emisor.rstrip("/")
        self.jwks_host = jwks_host
        self.kid = f"m8-doc-e2e-{uuid.uuid4().hex[:8]}"
        self._tmpdir = tempfile.TemporaryDirectory(prefix="m8-oidc-")
        self._key_path = Path(self._tmpdir.name) / "private.pem"
        self._server: HTTPServer | None = None
        self._thread: threading.Thread | None = None
        self._jwks: dict[str, Any] = {}

    def iniciar(self) -> None:
        subprocess.run(
            ["openssl", "genrsa", "-out", str(self._key_path), "2048"],
            check=True,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        modulus_out = subprocess.check_output(
            ["openssl", "rsa", "-in", str(self._key_path), "-modulus", "-noout"],
            stderr=subprocess.DEVNULL,
            text=True,
        ).strip()
        if not modulus_out.startswith("Modulus="):
            raise ErrorVerificacion("No se pudo extraer el módulo RSA con OpenSSL.")
        n_bytes = bytes.fromhex(modulus_out.split("=", 1)[1])
        e_bytes = (65537).to_bytes(3, "big")

        self._jwks = {
            "keys": [
                {
                    "kty": "RSA",
                    "kid": self.kid,
                    "alg": "RS256",
                    "use": "sig",
                    "n": b64url(n_bytes),
                    "e": b64url(e_bytes),
                }
            ]
        }

        parsed = urllib.parse.urlparse(self.emisor)
        base_path = parsed.path.rstrip("/")
        jwks_url = f"http://{self.jwks_host}:{self.puerto}{base_path}/jwks"
        discovery = {
            "issuer": self.emisor,
            "jwks_uri": jwks_url,
        }
        rutas = {
            f"{base_path}/.well-known/openid-configuration": discovery,
            "/.well-known/openid-configuration": discovery,
            f"{base_path}/jwks": self._jwks,
            "/jwks": self._jwks,
        }

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self) -> None:  # noqa: N802
                doc = rutas.get(self.path)
                if doc is None:
                    self.send_response(404)
                    self.end_headers()
                    return
                body = json.dumps(doc).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def log_message(self, fmt: str, *args: Any) -> None:
                return

        self._server = HTTPServer(("0.0.0.0", self.puerto), Handler)
        self._thread = threading.Thread(target=self._server.serve_forever, daemon=True)
        self._thread.start()

    def emitir_token(self, roles: list[str], sub: str | None = None) -> str:
        ahora = int(time.time())
        header = {"alg": "RS256", "typ": "JWT", "kid": self.kid}
        claims = {
            "iss": self.emisor,
            "sub": sub or str(uuid.uuid4()),
            "azp": "grupo-07",
            "iat": ahora,
            "nbf": ahora - 5,
            "exp": ahora + 300,
            "realm_access": {"roles": roles},
        }
        signing_input = (
            f"{b64url(json.dumps(header, separators=(',', ':')).encode('utf-8'))}."
            f"{b64url(json.dumps(claims, separators=(',', ':')).encode('utf-8'))}"
        )
        firma = subprocess.check_output(
            ["openssl", "dgst", "-sha256", "-sign", str(self._key_path)],
            input=signing_input.encode("ascii"),
            stderr=subprocess.DEVNULL,
        )
        return f"{signing_input}.{b64url(firma)}"

    def detener(self) -> None:
        if self._server is not None:
            self._server.shutdown()
            self._server.server_close()
        self._tmpdir.cleanup()


def obtener_token_keycloak(keycloak_url: str, client_id: str, client_secret: str) -> str:
    url = f"{keycloak_url.rstrip('/')}/protocol/openid-connect/token"
    form = urllib.parse.urlencode(
        {
            "grant_type": "client_credentials",
            "client_id": client_id,
            "client_secret": client_secret,
        }
    ).encode("utf-8")
    status, _, raw = http_request(
        "POST",
        url,
        headers={"Content-Type": "application/x-www-form-urlencoded"},
        body=form,
    )
    exigir(status == 200, f"Keycloak devolvió HTTP {status} al pedir token.")
    data = json.loads(raw.decode("utf-8"))
    token = data.get("access_token")
    exigir(isinstance(token, str) and len(token) > 0, "Keycloak no devolvió access_token.")
    return token


def esperar_consumidor_rabbitmq(
    rabbit_url: str,
    user: str,
    password: str,
    cola: str = "m8.eventos",
    timeout_s: float = 30.0,
) -> None:
    cred = base64.b64encode(f"{user}:{password}".encode("utf-8")).decode("ascii")
    url = f"{rabbit_url.rstrip('/')}/api/queues/%2F/{urllib.parse.quote(cola, safe='')}"

    def comprobar() -> None:
        status, _, resp = http_json("GET", url, headers={"Authorization": f"Basic {cred}"})
        exigir(status == 200 and isinstance(resp, dict), f"Cola '{cola}' no disponible todavía (HTTP {status}).")
        consumidores = resp.get("consumers") or 0
        exigir(consumidores > 0, f"Cola '{cola}' sin consumidores activos todavía.")

    esperar(f"consumidor activo en cola RabbitMQ '{cola}'", comprobar, timeout_s=timeout_s)


def publicar_en_rabbitmq(
    rabbit_url: str,
    user: str,
    password: str,
    exchange: str,
    routing_key: str,
    evento: dict[str, Any],
) -> None:
    cred = base64.b64encode(f"{user}:{password}".encode("utf-8")).decode("ascii")
    url = f"{rabbit_url.rstrip('/')}/api/exchanges/%2F/{urllib.parse.quote(exchange, safe='')}/publish"
    cuerpo = {
        "properties": {
            "content_type": "application/json",
            "delivery_mode": 2,
            "correlation_id": f"e2e-doc-{evento['eventoId']}",
        },
        "routing_key": routing_key,
        "payload": json.dumps(evento),
        "payload_encoding": "string",
    }
    status, _, resp = http_json(
        "POST",
        url,
        headers={"Authorization": f"Basic {cred}"},
        payload=cuerpo,
    )
    exigir(status == 200, f"RabbitMQ API devolvió HTTP {status}: {resp}")
    exigir(isinstance(resp, dict) and resp.get("routed") is True, f"Evento no enrutado en RabbitMQ: {resp}")


def buscar_correo_mailpit(
    mailpit_url: str,
    email_destino: str,
    notificacion_id: str,
    url_pdf_esperada: str,
) -> dict[str, Any]:
    status, _, listado = http_json("GET", f"{mailpit_url.rstrip('/')}/api/v1/messages?limit=25")
    exigir(status == 200 and isinstance(listado, dict), f"Mailpit devolvió HTTP {status}")
    mensajes = listado.get("messages") or []
    for msg in mensajes:
        destinatarios = [t.get("Address", "").lower() for t in (msg.get("To") or [])]
        if email_destino.lower() not in destinatarios:
            continue
        msg_id = msg.get("ID")
        if not msg_id:
            continue
        st_det, _, detalle = http_json("GET", f"{mailpit_url.rstrip('/')}/api/v1/message/{msg_id}")
        if st_det != 200 or not isinstance(detalle, dict):
            continue
        st_hdr, _, headers = http_json("GET", f"{mailpit_url.rstrip('/')}/api/v1/message/{msg_id}/headers")
        hdr_map = {k.lower(): v for k, v in headers.items()} if st_hdr == 200 and isinstance(headers, dict) else {}
        notif_hdrs = hdr_map.get("x-m8-notificacion-id") or []
        texto = f"{detalle.get('Text') or ''} {detalle.get('HTML') or ''}"
        if notificacion_id in notif_hdrs or url_pdf_esperada in texto:
            return {
                "id": msg_id,
                "para": destinatarios,
                "asunto": detalle.get("Subject"),
                "x_m8_notificacion_id": notif_hdrs,
                "contiene_url_pdf": url_pdf_esperada in texto,
                "creado": detalle.get("Date"),
            }
    raise ErrorVerificacion(
        f"Todavía no llegó a Mailpit el correo de reenvío para {email_destino} (notificacionId={notificacion_id})."
    )


def imprimir_titulo(texto: str) -> None:
    print()
    print("=" * 78)
    print(texto)
    print("=" * 78)


def imprimir_ok(paso: str, detalle: str) -> None:
    print(f"[OK] {paso}: {detalle}")


def parsear_args() -> argparse.Namespace:
    repo_root = Path(__file__).resolve().parent.parent
    env_file = cargar_env(repo_root / ".env")

    def env_o(clave: str, default: str = "") -> str:
        return os.environ.get(clave) or env_file.get(clave) or default

    api_port = env_o("API_PORT", "8088")

    parser = argparse.ArgumentParser(
        description="Verificación E2E de Documentos (QR, Comprobantes PDF con QuestPDF y Reenvío)."
    )
    parser.add_argument("--base-url", default=f"http://localhost:{api_port}")
    parser.add_argument("--rabbit-url", default="http://localhost:15672")
    parser.add_argument("--rabbit-user", default=env_o("RABBITMQ_USER"))
    parser.add_argument("--rabbit-password", default=env_o("RABBITMQ_PASSWORD"))
    parser.add_argument("--exchange", default="movilidad.eventos")
    parser.add_argument("--mailpit-url", default="http://localhost:8025")
    parser.add_argument("--keycloak-url", default="http://localhost:8080/realms/ds-2026-realm")
    parser.add_argument("--client-id", default="grupo-07")
    parser.add_argument("--client-secret", default=env_o("KEYCLOAK_CLIENT_SECRET"))
    parser.add_argument("--token", default="")
    parser.add_argument(
        "--oidc-efimero",
        action="store_true",
        help="Levanta un emisor OIDC/JWKS efímero RS256 para validar sin Keycloak local.",
    )
    parser.add_argument("--oidc-port", type=int, default=8080)
    parser.add_argument("--oidc-issuer", default="http://localhost:8080/realms/ds-2026-realm")
    parser.add_argument("--oidc-jwks-host", default="host.docker.internal")
    parser.add_argument("--timeout", type=float, default=30.0)
    parser.add_argument("--guardar-pdf", default="", help="Ruta opcional donde guardar el PDF descargado.")
    return parser.parse_args()


def main() -> int:
    args = parsear_args()
    base_url = args.base_url.rstrip("/")

    exigir(bool(args.rabbit_user and args.rabbit_password), "Faltan RABBITMQ_USER / RABBITMQ_PASSWORD.")

    print("# Verificación E2E del submódulo de Documentos (M8)")
    print(f"# Fecha UTC: {datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')}")
    print(f"# API: {base_url} | RabbitMQ: {args.rabbit_url} | Mailpit: {args.mailpit_url}")

    oidc: EmisorOidcEfimero | None = None
    try:
        # ------------------------------------------------------------------
        # 1. Salud y autenticación
        # ------------------------------------------------------------------
        imprimir_titulo("1. SALUD DE LA API Y AUTENTICACIÓN")

        status_health, _, body_health = http_json("GET", f"{base_url}/health")
        exigir(status_health == 200, f"GET /health devolvió HTTP {status_health}: {body_health}")
        imprimir_ok("GET /health", f"HTTP 200 ({body_health})")

        status_unauth, _, _ = http_json("GET", f"{base_url}/api/v1/comprobantes")
        exigir(status_unauth == 401, f"GET /api/v1/comprobantes sin token devolvió HTTP {status_unauth}, esperado 401")
        imprimir_ok("Protección JWT", "GET /api/v1/comprobantes sin token -> HTTP 401")

        if args.token:
            token = args.token
            modo_auth = "token provisto por CLI"
        elif args.oidc_efimero:
            oidc = EmisorOidcEfimero(args.oidc_port, args.oidc_issuer, args.oidc_jwks_host)
            oidc.iniciar()
            token = oidc.emitir_token(["SERVICIO", "OPERADOR"])
            modo_auth = f"emisor OIDC/JWKS efímero RS256 en :{args.oidc_port}"
        else:
            exigir(
                bool(args.client_secret),
                "Falta KEYCLOAK_CLIENT_SECRET (--client-secret o .env). "
                "Si no tenés Keycloak levantado, ejecutá con --oidc-efimero.",
            )
            token = obtener_token_keycloak(args.keycloak_url, args.client_id, args.client_secret)
            modo_auth = f"Keycloak ({args.keycloak_url})"

        imprimir_ok("Token JWT", f"Obtenido vía {modo_auth} (roles SERVICIO + OPERADOR)")
        auth_headers = {"Authorization": f"Bearer {token}"}

        # ------------------------------------------------------------------
        # 2. Flujo E2E de QR (RF-8.3)
        # ------------------------------------------------------------------
        imprimir_titulo("2. FLUJO QR (GENERAR -> IDEMPOTENCIA -> VALIDAR -> REVALIDAR)")

        viaje_qr_id = str(uuid.uuid4())
        cliente_qr_id = str(uuid.uuid4())
        idem_qr = str(uuid.uuid4())
        qr_payload = {"clienteId": cliente_qr_id, "validezSegundos": 600}

        st_qr1, hdr_qr1, qr1 = http_json(
            "POST",
            f"{base_url}/api/v1/viajes/{viaje_qr_id}/qr",
            headers={**auth_headers, "Idempotency-Key": idem_qr},
            payload=qr_payload,
        )
        if st_qr1 == 401 and args.oidc_efimero:
            raise ErrorVerificacion(
                "Generar QR devolvió HTTP 401 con --oidc-efimero: m8-api puede tener en caché la clave JWKS "
                "de una corrida efímera anterior. Ejecutá 'docker compose restart m8-api' y volvé a intentar."
            )
        exigir(st_qr1 == 201, f"Generar QR devolvió HTTP {st_qr1}: {qr1}")
        exigir("no-store" in hdr_qr1.get("cache-control", "").lower(), f"Falta Cache-Control: no-store ({hdr_qr1})")
        exigir(isinstance(qr1, dict) and bool(qr1.get("token")), f"Respuesta de QR sin token: {qr1}")
        imagen_b64 = qr1.get("imagenPng", "")
        exigir(
            isinstance(imagen_b64, str) and not imagen_b64.startswith("data:"),
            "imagenPng debe venir en base64 puro (sin prefijo data:image/png;base64,).",
        )
        png_bytes = base64.b64decode(imagen_b64, validate=True)
        exigir(png_bytes.startswith(b"\x89PNG\r\n\x1a\n"), "imagenPng decodificada no tiene firma PNG válida.")
        imprimir_ok(
            "Generar QR",
            f"HTTP 201 | qrId={qr1['qrId']} | PNG={len(png_bytes)} bytes (base64 puro) | Cache-Control=no-store",
        )

        # Reintento idempotente
        st_qr2, _, qr2 = http_json(
            "POST",
            f"{base_url}/api/v1/viajes/{viaje_qr_id}/qr",
            headers={**auth_headers, "Idempotency-Key": idem_qr},
            payload=qr_payload,
        )
        exigir(st_qr2 == 201, f"Reintento idempotente QR devolvió HTTP {st_qr2}: {qr2}")
        exigir(
            qr2.get("qrId") == qr1.get("qrId") and qr2.get("token") == qr1.get("token"),
            "El reintento idempotente devolvió un QR distinto al original.",
        )
        imprimir_ok("Reintento idempotente QR", f"HTTP 201 | mismo qrId={qr2['qrId']} y mismo token")

        # Validar QR (200)
        val_payload = {"token": qr1["token"], "viajeId": viaje_qr_id}
        st_val1, _, val1 = http_json(
            "POST",
            f"{base_url}/api/v1/qr/validaciones",
            headers={**auth_headers, "Idempotency-Key": str(uuid.uuid4())},
            payload=val_payload,
        )
        exigir(st_val1 == 200, f"Validar QR devolvió HTTP {st_val1}: {val1}")
        exigir(
            val1.get("qrId") == qr1["qrId"] and val1.get("viajeId") == viaje_qr_id and bool(val1.get("usadoEn")),
            f"Respuesta inesperada al validar QR: {val1}",
        )
        imprimir_ok("Validar QR", f"HTTP 200 | qrId={val1['qrId']} | usadoEn={val1['usadoEn']}")

        # Revalidar QR (409)
        st_val2, _, val2 = http_json(
            "POST",
            f"{base_url}/api/v1/qr/validaciones",
            headers={**auth_headers, "Idempotency-Key": str(uuid.uuid4())},
            payload=val_payload,
        )
        exigir(st_val2 == 409, f"Revalidar QR devolvió HTTP {st_val2}, esperado 409: {val2}")
        exigir(
            isinstance(val2, dict) and val2.get("type") == "/errores/qr-usado",
            f"Tipo de error inesperado al revalidar QR: {val2}",
        )
        imprimir_ok("Revalidar QR usado", f"HTTP 409 | type={val2['type']}")

        # ------------------------------------------------------------------
        # 3. Flujo E2E de Comprobantes PDF (QuestPDF en Linux) y Reenvío
        # ------------------------------------------------------------------
        imprimir_titulo("3. COMPROBANTES PDF (RABBITMQ -> QUESTPDF EN LINUX -> REENVÍO -> MAILPIT)")

        viaje_comp_id = str(uuid.uuid4())
        cliente_comp_id = str(uuid.uuid4())
        pago_id = str(uuid.uuid4())
        evento_id = str(uuid.uuid4())
        email_cliente = f"e2e.documentos.{viaje_comp_id[:8]}@ejemplo.test"

        evento_pago = {
            "eventoId": evento_id,
            "tipo": "PAGO_CAPTURADO",
            "origen": "M7",
            "ocurridoEn": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
            "viajeId": viaje_comp_id,
            "pagoId": pago_id,
            "destinatarios": [
                {
                    "usuarioId": cliente_comp_id,
                    "rol": "CLIENTE",
                    "email": email_cliente,
                    "canalesPreferidos": ["EMAIL"],
                }
            ],
            "detalle": {
                "origen": "Av. 9 de Julio 1000",
                "destino": "Aeropuerto Internacional",
                "tipoVehiculo": "AUTO",
                "importe": {"monto": 4850.50, "moneda": "ARS"},
            },
        }

        esperar_consumidor_rabbitmq(
            args.rabbit_url,
            args.rabbit_user,
            args.rabbit_password,
            timeout_s=args.timeout,
        )
        publicar_en_rabbitmq(
            args.rabbit_url,
            args.rabbit_user,
            args.rabbit_password,
            args.exchange,
            "pago.capturado",
            evento_pago,
        )
        imprimir_ok(
            "Publicar PAGO_CAPTURADO",
            f"Enrutado en '{args.exchange}' (pago.capturado) | eventoId={evento_id} | viajeId={viaje_comp_id}",
        )

        # Esperar generación en segundo plano (PENDIENTE -> GENERADO)
        def comprobar_generado() -> dict[str, Any]:
            st, _, data = http_json(
                "GET",
                f"{base_url}/api/v1/comprobantes?viajeId={viaje_comp_id}&clienteId={cliente_comp_id}",
                headers=auth_headers,
            )
            exigir(st == 200 and isinstance(data, dict), f"Listar comprobantes devolvió HTTP {st}: {data}")
            items = data.get("items") or []
            exigir(len(items) == 1, f"Se esperaba 1 comprobante y hay {len(items)}")
            comp = items[0]
            exigir(
                comp.get("estado") == "GENERADO",
                f"Comprobante {comp.get('comprobanteId')} todavía en estado {comp.get('estado')}",
            )
            return data

        pagina = esperar("comprobante en estado GENERADO", comprobar_generado, timeout_s=args.timeout)
        comp_lista = pagina["items"][0]
        comprobante_id = comp_lista["comprobanteId"]
        imprimir_ok(
            "Listar comprobantes",
            f"HTTP 200 | totalElementos={pagina['totalElementos']} | comprobanteId={comprobante_id} | estado=GENERADO",
        )

        # Ver detalle del comprobante
        st_det, _, comp_det = http_json(
            "GET",
            f"{base_url}/api/v1/comprobantes/{comprobante_id}",
            headers=auth_headers,
        )
        exigir(st_det == 200 and isinstance(comp_det, dict), f"Detalle comprobante devolvió HTTP {st_det}: {comp_det}")
        exigir(comp_det.get("comprobanteId") == comprobante_id, "comprobanteId no coincide.")
        exigir(comp_det.get("motivo") == "PAGO", f"Motivo esperado PAGO, recibido {comp_det.get('motivo')}")
        exigir(comp_det.get("estado") == "GENERADO", f"Estado esperado GENERADO, recibido {comp_det.get('estado')}")
        exigir(comp_det.get("pagoId") == pago_id, f"pagoId no coincide: {comp_det.get('pagoId')}")
        url_pdf_esperada = f"/api/v1/comprobantes/{comprobante_id}/pdf"
        exigir(comp_det.get("urlPdf") == url_pdf_esperada, f"urlPdf inesperado: {comp_det.get('urlPdf')}")
        exigir(bool(comp_det.get("emitidoEn")), "emitidoEn vacío.")
        imprimir_ok(
            "Detalle comprobante",
            f"HTTP 200 | motivo={comp_det['motivo']} | importe={comp_det.get('importe')} | emitidoEn={comp_det['emitidoEn']}",
        )

        # Descargar PDF y verificar cabecera %PDF- (QuestPDF 2026.9.1 en Linux)
        st_pdf, hdr_pdf, pdf_bytes = http_request(
            "GET",
            f"{base_url}{url_pdf_esperada}",
            headers=auth_headers,
        )
        exigir(st_pdf == 200, f"Descargar PDF devolvió HTTP {st_pdf}")
        exigir(
            "application/pdf" in hdr_pdf.get("content-type", "").lower(),
            f"Content-Type inesperado en PDF: {hdr_pdf.get('content-type')}",
        )
        exigir(
            "no-store" in hdr_pdf.get("cache-control", "").lower(),
            f"Falta Cache-Control: no-store en PDF ({hdr_pdf})",
        )
        exigir(pdf_bytes.startswith(b"%PDF-"), f"El archivo descargado no comienza con %PDF-: {pdf_bytes[:16]!r}")
        exigir(b"%%EOF" in pdf_bytes[-128:], "El PDF descargado no contiene marcador de cierre %%EOF.")
        cabecera_pdf = pdf_bytes[:8].decode("ascii", errors="replace")
        if args.guardar_pdf:
            Path(args.guardar_pdf).write_bytes(pdf_bytes)
        imprimir_ok(
            "Descargar PDF (QuestPDF en Linux)",
            f"HTTP 200 | Content-Type=application/pdf | Cache-Control=no-store | cabecera={cabecera_pdf!r} | {len(pdf_bytes)} bytes",
        )

        # Reenviar comprobante por EMAIL (202 Accepted)
        idem_reenvio = str(uuid.uuid4())
        st_ree, hdr_ree, reenvio = http_json(
            "POST",
            f"{base_url}/api/v1/comprobantes/{comprobante_id}/reenvios",
            headers={**auth_headers, "Idempotency-Key": idem_reenvio},
            payload={"canal": "EMAIL"},
        )
        exigir(st_ree == 202, f"Reenviar comprobante devolvió HTTP {st_ree}: {reenvio}")
        exigir(isinstance(reenvio, dict) and bool(reenvio.get("notificacionId")), f"Reenvío sin notificacionId: {reenvio}")
        exigir(reenvio.get("destinatarioId") == cliente_comp_id, f"destinatarioId inesperado: {reenvio.get('destinatarioId')}")
        exigir(reenvio.get("canal") == "EMAIL", f"Canal esperado EMAIL, recibido {reenvio.get('canal')}")
        exigir(reenvio.get("asunto") == "Reenvío de comprobante", f"Asunto inesperado: {reenvio.get('asunto')}")
        exigir(email_cliente not in json.dumps(reenvio), "La respuesta de reenvío no debe exponer el email del cliente.")
        exigir(bool(hdr_ree.get("location")), "Falta header Location en respuesta 202 de reenvío.")
        notificacion_id = reenvio["notificacionId"]
        imprimir_ok(
            "Reenviar comprobante por EMAIL",
            f"HTTP 202 | notificacionId={notificacion_id} | estado={reenvio.get('estado')} | Location={hdr_ree['location']}",
        )

        # Comprobar llegada del correo en Mailpit
        correo = esperar(
            "correo de reenvío en Mailpit",
            lambda: buscar_correo_mailpit(args.mailpit_url, email_cliente, notificacion_id, url_pdf_esperada),
            timeout_s=args.timeout,
        )
        exigir(correo["contiene_url_pdf"], "El correo en Mailpit no contiene la ruta del PDF del comprobante.")
        imprimir_ok(
            "Llegada a Mailpit",
            f"Mailpit ID={correo['id']} | asunto='{correo['asunto']}' | "
            f"X-M8-Notificacion-Id={correo['x_m8_notificacion_id']} | incluye {url_pdf_esperada}",
        )

        imprimir_titulo("RESULTADO: TODAS LAS VERIFICACIONES E2E DE DOCUMENTOS PASARON EN VERDE")
        return 0
    except Exception as exc:  # noqa: BLE001
        print(f"\n[ERROR] Falló la verificación E2E: {exc}", file=sys.stderr)
        return 1
    finally:
        if oidc is not None:
            oidc.detener()


if __name__ == "__main__":
    sys.exit(main())
