#!/usr/bin/env python3
"""
Prueba de carga reproducible del submódulo de Documentos (RNF-16) usando Python asyncio.

Mide latencias (p50, p95, p99, promedio, máximo), throughput (req/s), tasa de errores,
tasa de 5xx y consumo de CPU/RAM por contenedor (usando observability/sampler.py) sobre:
  1. POST /api/v1/viajes/{id}/qr
  2. POST /api/v1/qr/validaciones
  3. GET  /api/v1/comprobantes/{id}/pdf

Funciona sin dependencias externas de pip (solo librería estándar de Python 3).
Soporta autenticación vía Keycloak (.env / --client-secret), --token o --oidc-efimero.
"""

from __future__ import annotations

import argparse
import asyncio
import base64
import http.client
import json
import math
import os
import statistics
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from dataclasses import dataclass, field
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from observability import sampler as docker_sampler  # noqa: E402


class ErrorCarga(RuntimeError):
    """Error de preparación o ejecución de la prueba de carga."""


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
    req = urllib.request.Request(url, data=raw_body, headers=req_headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            resp_headers = {k.lower(): v for k, v in resp.headers.items()}
            raw = resp.read()
            status = resp.status
    except urllib.error.HTTPError as err:
        resp_headers = {k.lower(): v for k, v in err.headers.items()} if err.headers else {}
        raw = err.read()
        status = err.code
    if not raw:
        return status, resp_headers, None
    try:
        return status, resp_headers, json.loads(raw.decode("utf-8"))
    except Exception:
        return status, resp_headers, raw


class EmisorOidcEfimero:
    """Emisor OIDC/JWKS mínimo con clave RSA-2048 efímera usando OpenSSL."""

    def __init__(self, puerto: int, emisor: str, jwks_host: str) -> None:
        self.puerto = puerto
        self.emisor = emisor.rstrip("/")
        self.jwks_host = jwks_host
        self.kid = f"m8-perf-{uuid.uuid4().hex[:8]}"
        self._tmpdir = tempfile.TemporaryDirectory(prefix="m8-perf-oidc-")
        self._key_path = Path(self._tmpdir.name) / "private.pem"
        self._server: HTTPServer | None = None
        self._thread: threading.Thread | None = None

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
        n_bytes = bytes.fromhex(modulus_out.split("=", 1)[1])
        e_bytes = (65537).to_bytes(3, "big")
        jwks = {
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
        discovery = {
            "issuer": self.emisor,
            "jwks_uri": f"http://{self.jwks_host}:{self.puerto}{base_path}/jwks",
        }
        rutas = {
            f"{base_path}/.well-known/openid-configuration": discovery,
            "/.well-known/openid-configuration": discovery,
            f"{base_path}/jwks": jwks,
            "/jwks": jwks,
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

    def emitir_token(self, roles: list[str]) -> str:
        ahora = int(time.time())
        header = {"alg": "RS256", "typ": "JWT", "kid": self.kid}
        claims = {
            "iss": self.emisor,
            "sub": str(uuid.uuid4()),
            "azp": "grupo-07",
            "iat": ahora,
            "nbf": ahora - 5,
            "exp": ahora + 900,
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
    req = urllib.request.Request(
        url,
        data=form,
        headers={"Content-Type": "application/x-www-form-urlencoded"},
        method="POST",
    )
    with urllib.request.urlopen(req, timeout=10.0) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    token = data.get("access_token")
    if not token:
        raise ErrorCarga("Keycloak no devolvió access_token.")
    return token


def percentil(valores_ordenados: list[float], p: float) -> float:
    if not valores_ordenados:
        return 0.0
    if len(valores_ordenados) == 1:
        return valores_ordenados[0]
    pos = (len(valores_ordenados) - 1) * (p / 100.0)
    bajo = math.floor(pos)
    alto = math.ceil(pos)
    if bajo == alto:
        return valores_ordenados[bajo]
    frac = pos - bajo
    return valores_ordenados[bajo] * (1.0 - frac) + valores_ordenados[alto] * frac


@dataclass
class ResultadoEscenario:
    nombre: str
    endpoint: str
    concurrencia: int
    duracion_real_s: float
    latencias_ms: list[float] = field(default_factory=list)
    ok: int = 0
    errores_4xx: int = 0
    errores_5xx: int = 0
    errores_transporte: int = 0
    bytes_recibidos: int = 0
    codigos: dict[int, int] = field(default_factory=dict)

    @property
    def total(self) -> int:
        return self.ok + self.errores_4xx + self.errores_5xx + self.errores_transporte

    @property
    def rps(self) -> float:
        return self.total / self.duracion_real_s if self.duracion_real_s > 0 else 0.0

    @property
    def tasa_5xx_pct(self) -> float:
        return (self.errores_5xx / self.total * 100.0) if self.total > 0 else 0.0

    @property
    def tasa_error_pct(self) -> float:
        fallos = self.errores_4xx + self.errores_5xx + self.errores_transporte
        return (fallos / self.total * 100.0) if self.total > 0 else 0.0

    def resumen(self) -> dict[str, Any]:
        ordenadas = sorted(self.latencias_ms)
        return {
            "nombre": self.nombre,
            "endpoint": self.endpoint,
            "concurrencia": self.concurrencia,
            "duracion_s": round(self.duracion_real_s, 2),
            "total_requests": self.total,
            "ok": self.ok,
            "rps": round(self.rps, 2),
            "avg_ms": round(statistics.fmean(ordenadas), 2) if ordenadas else 0.0,
            "p50_ms": round(percentil(ordenadas, 50), 2),
            "p95_ms": round(percentil(ordenadas, 95), 2),
            "p99_ms": round(percentil(ordenadas, 99), 2),
            "max_ms": round(ordenadas[-1], 2) if ordenadas else 0.0,
            "errores_4xx": self.errores_4xx,
            "errores_5xx": self.errores_5xx,
            "errores_transporte": self.errores_transporte,
            "tasa_5xx_pct": round(self.tasa_5xx_pct, 4),
            "tasa_error_pct": round(self.tasa_error_pct, 4),
            "codigos": self.codigos,
            "bytes_promedio": round(self.bytes_recibidos / self.ok, 1) if self.ok > 0 else 0.0,
        }


class MuestreadorRecursos:
    """Captura muestras periódicas de CPU/RAM usando observability/sampler.py."""

    def __init__(
        self,
        docker_project: str,
        intervalo_s: float = 2.0,
        otlp_http_url: str = "",
    ) -> None:
        self.docker_project = docker_project
        self.intervalo_s = intervalo_s
        self.otlp_http_url = otlp_http_url.rstrip("/")
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        self.muestras_totales = 0
        self.cpu_por_servicio: dict[str, list[float]] = {}
        self.mem_mib_por_servicio: dict[str, list[float]] = {}
        self.activo = False

    def iniciar(self) -> None:
        self._thread = threading.Thread(target=self._loop, daemon=True)
        self._thread.start()

    def _exportar_otlp(self, metrics: list[dict[str, Any]]) -> None:
        if not self.otlp_http_url or not metrics:
            return
        parsed = urllib.parse.urlparse(self.otlp_http_url)
        host = parsed.hostname or "127.0.0.1"
        port = parsed.port or (443 if parsed.scheme == "https" else 80)
        path = (parsed.path or "").rstrip("/") + "/v1/metrics"
        payload = {
            "resourceMetrics": [
                {
                    "resource": {
                        "attributes": [
                            docker_sampler.attr("service.name", "m8-docker-sampler")
                        ]
                    },
                    "scopeMetrics": [
                        {"scope": {"name": "m8.docker"}, "metrics": metrics}
                    ],
                }
            ]
        }
        conn = http.client.HTTPConnection(host, port, timeout=3.0)
        try:
            conn.request(
                "POST",
                path,
                body=json.dumps(payload),
                headers={"Content-Type": "application/json"},
            )
            resp = conn.getresponse()
            resp.read()
        except Exception:
            pass
        finally:
            conn.close()

    def _tomar_muestra(self) -> None:
        metrics = docker_sampler.collect(None, self.docker_project, timeout=5.0)
        if not metrics:
            return
        self.activo = True
        self.muestras_totales += 1
        for metric in metrics:
            name = metric.get("name")
            for dp in metric.get("gauge", {}).get("dataPoints", []):
                attrs = {
                    a["key"]: a["value"].get("stringValue", "")
                    for a in dp.get("attributes", [])
                }
                service = attrs.get("service") or attrs.get("container") or "desconocido"
                if name == "m8.container.cpu.percent" and "asDouble" in dp:
                    self.cpu_por_servicio.setdefault(service, []).append(float(dp["asDouble"]))
                elif name == "m8.container.memory" and "asInt" in dp:
                    mib = int(dp["asInt"]) / (1024.0 * 1024.0)
                    self.mem_mib_por_servicio.setdefault(service, []).append(mib)
        self._exportar_otlp(metrics)

    def _loop(self) -> None:
        while not self._stop.is_set():
            try:
                self._tomar_muestra()
            except Exception:
                pass
            self._stop.wait(self.intervalo_s)

    def detener(self) -> dict[str, dict[str, float]]:
        self._stop.set()
        if self._thread is not None:
            self._thread.join(timeout=6.0)
        resumen: dict[str, dict[str, float]] = {}
        servicios = sorted(set(self.cpu_por_servicio) | set(self.mem_mib_por_servicio))
        for svc in servicios:
            cpus = self.cpu_por_servicio.get(svc, [])
            mems = self.mem_mib_por_servicio.get(svc, [])
            resumen[svc] = {
                "muestras": len(cpus) or len(mems),
                "cpu_avg_pct": round(statistics.fmean(cpus), 2) if cpus else 0.0,
                "cpu_peak_pct": round(max(cpus), 2) if cpus else 0.0,
                "ram_avg_mib": round(statistics.fmean(mems), 2) if mems else 0.0,
                "ram_peak_mib": round(max(mems), 2) if mems else 0.0,
            }
        return resumen


def preparar_comprobante_generado(
    base_url: str,
    rabbit_url: str,
    rabbit_user: str,
    rabbit_password: str,
    exchange: str,
    auth_headers: dict[str, str],
    timeout_s: float = 30.0,
) -> str:
    cred = base64.b64encode(f"{rabbit_user}:{rabbit_password}".encode("utf-8")).decode("ascii")
    cola_url = f"{rabbit_url.rstrip('/')}/api/queues/%2F/m8.eventos"
    limite = time.monotonic() + timeout_s
    while time.monotonic() < limite:
        st, _, info = http_json("GET", cola_url, headers={"Authorization": f"Basic {cred}"})
        if st == 200 and isinstance(info, dict) and (info.get("consumers") or 0) > 0:
            break
        time.sleep(0.5)
    else:
        raise ErrorCarga("Timeout esperando consumidor activo en RabbitMQ (cola m8.eventos).")

    viaje_id = str(uuid.uuid4())
    cliente_id = str(uuid.uuid4())
    pago_id = str(uuid.uuid4())
    evento_id = str(uuid.uuid4())
    evento = {
        "eventoId": evento_id,
        "tipo": "PAGO_CAPTURADO",
        "origen": "M7",
        "ocurridoEn": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "viajeId": viaje_id,
        "pagoId": pago_id,
        "destinatarios": [
            {
                "usuarioId": cliente_id,
                "rol": "CLIENTE",
                "email": f"perf.doc.{viaje_id[:8]}@ejemplo.test",
                "canalesPreferidos": ["EMAIL"],
            }
        ],
        "detalle": {
            "origen": "Av. Sarmiento 100",
            "destino": "Aeropuerto",
            "tipoVehiculo": "AUTO",
            "importe": {"monto": 5200.00, "moneda": "ARS"},
        },
    }
    pub_url = f"{rabbit_url.rstrip('/')}/api/exchanges/%2F/{urllib.parse.quote(exchange, safe='')}/publish"
    st_pub, _, resp_pub = http_json(
        "POST",
        pub_url,
        headers={"Authorization": f"Basic {cred}"},
        payload={
            "properties": {
                "content_type": "application/json",
                "delivery_mode": 2,
                "correlation_id": f"perf-{evento_id}",
            },
            "routing_key": "pago.capturado",
            "payload": json.dumps(evento),
            "payload_encoding": "string",
        },
    )
    if st_pub != 200 or not isinstance(resp_pub, dict) or resp_pub.get("routed") is not True:
        raise ErrorCarga(f"No se pudo publicar PAGO_CAPTURADO en RabbitMQ: HTTP {st_pub} {resp_pub}")

    limite = time.monotonic() + timeout_s
    comprobante_id = ""
    while time.monotonic() < limite:
        st, _, data = http_json(
            "GET",
            f"{base_url}/api/v1/comprobantes?viajeId={viaje_id}&clienteId={cliente_id}",
            headers=auth_headers,
        )
        if st == 200 and isinstance(data, dict):
            items = data.get("items") or []
            if items and items[0].get("estado") == "GENERADO":
                comprobante_id = items[0]["comprobanteId"]
                break
        time.sleep(0.4)
    if not comprobante_id:
        raise ErrorCarga("Timeout esperando que el comprobante de prueba pase a estado GENERADO.")

    # Warm-up de descarga PDF para precargar QuestPDF/Skia antes de medir.
    req = urllib.request.Request(
        f"{base_url}/api/v1/comprobantes/{comprobante_id}/pdf",
        headers=auth_headers,
        method="GET",
    )
    with urllib.request.urlopen(req, timeout=15.0) as resp:
        pdf_bytes = resp.read()
        if resp.status != 200 or not pdf_bytes.startswith(b"%PDF-"):
            raise ErrorCarga("El warm-up de descarga PDF no devolvió un PDF válido.")

    return comprobante_id


def _http_call(
    conn: http.client.HTTPConnection,
    method: str,
    path: str,
    headers: dict[str, str],
    body: bytes | None = None,
) -> tuple[int, bytes]:
    try:
        conn.request(method, path, body=body, headers=headers)
        resp = conn.getresponse()
        data = resp.read()
        return resp.status, data
    except (http.client.HTTPException, OSError):
        conn.close()
        conn.connect()
        conn.request(method, path, body=body, headers=headers)
        resp = conn.getresponse()
        data = resp.read()
        return resp.status, data


async def ejecutar_escenario(
    *,
    nombre: str,
    endpoint: str,
    base_url: str,
    token: str,
    concurrencia: int,
    duracion_s: float,
    modo: str,
    comprobante_id: str = "",
) -> ResultadoEscenario:
    parsed = urllib.parse.urlparse(base_url)
    host = parsed.hostname or "localhost"
    port = parsed.port or (443 if parsed.scheme == "https" else 80)

    res = ResultadoEscenario(
        nombre=nombre,
        endpoint=endpoint,
        concurrencia=concurrencia,
        duracion_real_s=duracion_s,
    )
    lock = threading.Lock()
    inicio = time.perf_counter()
    fin = inicio + duracion_s

    def worker_sync() -> None:
        conn = http.client.HTTPConnection(host, port, timeout=15.0)
        base_headers = {
            "Authorization": f"Bearer {token}",
            "Connection": "keep-alive",
        }
        try:
            while time.perf_counter() < fin:
                if modo == "qr_generar":
                    viaje_id = str(uuid.uuid4())
                    body = json.dumps(
                        {"clienteId": str(uuid.uuid4()), "validezSegundos": 600}
                    ).encode("utf-8")
                    hdrs = {
                        **base_headers,
                        "Content-Type": "application/json",
                        "Idempotency-Key": str(uuid.uuid4()),
                    }
                    t0 = time.perf_counter()
                    try:
                        status, data = _http_call(conn, "POST", f"/api/v1/viajes/{viaje_id}/qr", hdrs, body)
                        ms = (time.perf_counter() - t0) * 1000.0
                        ok = status == 201
                    except Exception:
                        status, data, ms, ok = 0, b"", (time.perf_counter() - t0) * 1000.0, False

                elif modo == "qr_validar":
                    # Pre-emisión fuera del cronómetro para medir exclusivamente POST /api/v1/qr/validaciones.
                    viaje_id = str(uuid.uuid4())
                    body_gen = json.dumps(
                        {"clienteId": str(uuid.uuid4()), "validezSegundos": 600}
                    ).encode("utf-8")
                    hdrs_gen = {
                        **base_headers,
                        "Content-Type": "application/json",
                        "Idempotency-Key": str(uuid.uuid4()),
                    }
                    try:
                        st_gen, data_gen = _http_call(
                            conn, "POST", f"/api/v1/viajes/{viaje_id}/qr", hdrs_gen, body_gen
                        )
                        if st_gen != 201:
                            continue
                        qr_token = json.loads(data_gen.decode("utf-8"))["token"]
                    except Exception:
                        continue

                    if time.perf_counter() >= fin:
                        break

                    body_val = json.dumps({"token": qr_token, "viajeId": viaje_id}).encode("utf-8")
                    hdrs_val = {
                        **base_headers,
                        "Content-Type": "application/json",
                        "Idempotency-Key": str(uuid.uuid4()),
                    }
                    t0 = time.perf_counter()
                    try:
                        status, data = _http_call(conn, "POST", "/api/v1/qr/validaciones", hdrs_val, body_val)
                        ms = (time.perf_counter() - t0) * 1000.0
                        ok = status == 200
                    except Exception:
                        status, data, ms, ok = 0, b"", (time.perf_counter() - t0) * 1000.0, False

                elif modo == "comprobante_pdf":
                    t0 = time.perf_counter()
                    try:
                        status, data = _http_call(
                            conn, "GET", f"/api/v1/comprobantes/{comprobante_id}/pdf", base_headers
                        )
                        ms = (time.perf_counter() - t0) * 1000.0
                        ok = status == 200 and data.startswith(b"%PDF-")
                    except Exception:
                        status, data, ms, ok = 0, b"", (time.perf_counter() - t0) * 1000.0, False
                else:
                    raise ErrorCarga(f"Modo desconocido: {modo}")

                with lock:
                    res.latencias_ms.append(ms)
                    if status == 0:
                        res.errores_transporte += 1
                    else:
                        res.codigos[status] = res.codigos.get(status, 0) + 1
                        if ok:
                            res.ok += 1
                            res.bytes_recibidos += len(data)
                        elif 500 <= status < 600:
                            res.errores_5xx += 1
                        else:
                            res.errores_4xx += 1
        finally:
            conn.close()

    await asyncio.gather(*(asyncio.to_thread(worker_sync) for _ in range(concurrencia)))
    res.duracion_real_s = time.perf_counter() - inicio
    return res


def generar_reporte_markdown(
    *,
    fecha_utc: str,
    base_url: str,
    concurrencia: int,
    duracion_s: float,
    resultados: list[dict[str, Any]],
    recursos: dict[str, dict[str, float]],
    muestras_recursos: int,
    otlp_activo: bool,
) -> str:
    lineas = [
        "# Reporte de Performance — Submódulo de Documentos (RNF-16)",
        "",
        f"- **Fecha UTC:** {fecha_utc}",
        f"- **Target API:** `{base_url}` (Docker Compose en Linux `mcr.microsoft.com/dotnet/aspnet:8.0`)",
        f"- **Perfil de carga:** {concurrencia} workers concurrentes (`asyncio`) durante {duracion_s:.0f} s por endpoint (con warm-up previo).",
        f"- **Observabilidad:** `m8-api` conectado a la red `m8-observability` con OTLP habilitado ({'sí' if otlp_activo else 'no'}) + muestreador `observability/sampler.py` ({muestras_recursos} muestras).",
        "",
        "## 1. Latencias, throughput y tasa de errores HTTP",
        "",
        "| Escenario | Endpoint | Requests | Req/s | Avg (ms) | p50 (ms) | p95 (ms) | p99 (ms) | Max (ms) | Tasa 5xx | Errores totales |",
        "| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
    ]
    for r in resultados:
        errores = r["errores_4xx"] + r["errores_5xx"] + r["errores_transporte"]
        lineas.append(
            f"| {r['nombre']} | `{r['endpoint']}` | {r['total_requests']} | {r['rps']:.1f} | "
            f"{r['avg_ms']:.2f} | {r['p50_ms']:.2f} | {r['p95_ms']:.2f} | {r['p99_ms']:.2f} | "
            f"{r['max_ms']:.2f} | {r['tasa_5xx_pct']:.2f}% ({r['errores_5xx']}) | "
            f"{r['tasa_error_pct']:.2f}% ({errores}) |"
        )

    lineas.extend(
        [
            "",
            "## 2. Consumo de CPU y RAM durante la carga (`observability/sampler.py`)",
            "",
        ]
    )
    if recursos:
        lineas.extend(
            [
                "| Servicio | Muestras | CPU promedio (%) | CPU pico (%) | RAM promedio (MiB) | RAM pico (MiB) |",
                "| --- | ---: | ---: | ---: | ---: | ---: |",
            ]
        )
        for svc, datos in recursos.items():
            lineas.append(
                f"| `{svc}` | {datos['muestras']} | {datos['cpu_avg_pct']:.2f}% | "
                f"{datos['cpu_peak_pct']:.2f}% | {datos['ram_avg_mib']:.1f} | {datos['ram_peak_mib']:.1f} |"
            )
    else:
        lineas.append("_No se recolectaron muestras de Docker (ejecutar con acceso a `/var/run/docker.sock` o `docker` CLI)._")

    lineas.extend(
        [
            "",
            "## 3. Observaciones",
            "",
            "- `POST /api/v1/viajes/{id}/qr` y `POST /api/v1/qr/validaciones` operan contra **Redis real** con claves de idempotencia y `viajeId` únicos por iteración.",
            "- `GET /api/v1/comprobantes/{id}/pdf` renderiza el documento al vuelo con **QuestPDF 2026.9.1** dentro de Linux (`aspnet:8.0`) verificando firma `%PDF-` en cada respuesta.",
            "- Las métricas de aplicación (`m8.qr.*`, `m8.comprobantes.*`, latencias HTTP) y de contenedores (`m8.container.cpu.percent`, `m8.container.memory`) se exportan por OTLP para su visualización en Grafana (`observability/m8-dashboard.json`).",
            "",
        ]
    )
    return "\n".join(lineas)


def parsear_args() -> argparse.Namespace:
    env_file = cargar_env(REPO_ROOT / ".env")

    def env_o(clave: str, default: str = "") -> str:
        return os.environ.get(clave) or env_file.get(clave) or default

    api_port = env_o("API_PORT", "8088")

    parser = argparse.ArgumentParser(
        description="Prueba de carga reproducible para Documentos (QR y Comprobantes PDF)."
    )
    parser.add_argument("--base-url", default=f"http://localhost:{api_port}")
    parser.add_argument("--rabbit-url", default="http://localhost:15672")
    parser.add_argument("--rabbit-user", default=env_o("RABBITMQ_USER"))
    parser.add_argument("--rabbit-password", default=env_o("RABBITMQ_PASSWORD"))
    parser.add_argument("--exchange", default="movilidad.eventos")
    parser.add_argument("--keycloak-url", default="http://localhost:8080/realms/ds-2026-realm")
    parser.add_argument("--client-id", default="grupo-07")
    parser.add_argument("--client-secret", default=env_o("KEYCLOAK_CLIENT_SECRET"))
    parser.add_argument("--token", default="")
    parser.add_argument("--oidc-efimero", action="store_true")
    parser.add_argument("--oidc-port", type=int, default=8080)
    parser.add_argument("--oidc-issuer", default="http://localhost:8080/realms/ds-2026-realm")
    parser.add_argument("--oidc-jwks-host", default="host.docker.internal")
    parser.add_argument("--concurrencia", type=int, default=20, help="Workers concurrentes por escenario.")
    parser.add_argument("--duracion", type=float, default=15.0, help="Duración en segundos por escenario.")
    parser.add_argument("--docker-project", default=os.environ.get("M8_METRICS_COMPOSE_PROJECT", "2026-07-tpi"))
    parser.add_argument("--intervalo-muestreo", type=float, default=2.0)
    parser.add_argument("--otlp-http-url", default="", help="Ej: http://host.docker.internal:4318")
    parser.add_argument("--sin-muestreo-docker", action="store_true")
    parser.add_argument("--salida-md", default="", help="Ruta donde guardar el reporte Markdown.")
    parser.add_argument("--salida-json", default="", help="Ruta opcional donde guardar los datos en JSON.")
    return parser.parse_args()


async def ejecutar_async(args: argparse.Namespace) -> int:
    base_url = args.base_url.rstrip("/")
    fecha_utc = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

    st_h, _, _ = http_json("GET", f"{base_url}/health")
    if st_h != 200:
        raise ErrorCarga(f"GET /health devolvió HTTP {st_h}.")

    oidc: EmisorOidcEfimero | None = None
    muestreador: MuestreadorRecursos | None = None
    try:
        if args.token:
            token = args.token
        elif args.oidc_efimero:
            oidc = EmisorOidcEfimero(args.oidc_port, args.oidc_issuer, args.oidc_jwks_host)
            oidc.iniciar()
            token = oidc.emitir_token(["SERVICIO", "OPERADOR"])
        else:
            if not args.client_secret:
                raise ErrorCarga("Falta KEYCLOAK_CLIENT_SECRET (--client-secret o .env) o usar --oidc-efimero.")
            token = obtener_token_keycloak(args.keycloak_url, args.client_id, args.client_secret)

        auth_headers = {"Authorization": f"Bearer {token}"}

        # Warm-up de QR (y verificación temprana de autenticación).
        warm_viaje = str(uuid.uuid4())
        st_w, _, body_w = http_json(
            "POST",
            f"{base_url}/api/v1/viajes/{warm_viaje}/qr",
            headers={**auth_headers, "Idempotency-Key": str(uuid.uuid4())},
            payload={"clienteId": str(uuid.uuid4()), "validezSegundos": 600},
        )
        if st_w == 401 and args.oidc_efimero:
            raise ErrorCarga(
                "HTTP 401 en warm-up con --oidc-efimero: reiniciá m8-api ('docker compose restart m8-api') "
                "para limpiar la caché JWKS y volvé a intentar."
            )
        if st_w != 201:
            raise ErrorCarga(f"Warm-up de QR devolvió HTTP {st_w}: {body_w}")

        print("[SETUP] Preparando comprobante GENERADO vía RabbitMQ + warm-up QuestPDF...")
        comprobante_id = preparar_comprobante_generado(
            base_url,
            args.rabbit_url,
            args.rabbit_user,
            args.rabbit_password,
            args.exchange,
            auth_headers,
        )
        print(f"[SETUP] Comprobante listo: {comprobante_id}")

        if not args.sin_muestreo_docker:
            muestreador = MuestreadorRecursos(
                args.docker_project,
                intervalo_s=args.intervalo_muestreo,
                otlp_http_url=args.otlp_http_url,
            )
            muestreador.iniciar()

        escenarios = [
            ("Generar QR", "POST /api/v1/viajes/{id}/qr", "qr_generar"),
            ("Validar QR", "POST /api/v1/qr/validaciones", "qr_validar"),
            ("Descargar PDF", "GET /api/v1/comprobantes/{id}/pdf", "comprobante_pdf"),
        ]
        resultados: list[dict[str, Any]] = []
        for nombre, endpoint, modo in escenarios:
            print(f"[CARGA] Ejecutando '{nombre}' ({endpoint}) — {args.concurrencia} workers × {args.duracion:.0f}s...")
            res = await ejecutar_escenario(
                nombre=nombre,
                endpoint=endpoint,
                base_url=base_url,
                token=token,
                concurrencia=args.concurrencia,
                duracion_s=args.duracion,
                modo=modo,
                comprobante_id=comprobante_id,
            )
            resumen = res.resumen()
            resultados.append(resumen)
            print(
                f"        -> {resumen['total_requests']} req ({resumen['rps']:.1f} req/s) | "
                f"p50={resumen['p50_ms']} ms | p95={resumen['p95_ms']} ms | p99={resumen['p99_ms']} ms | "
                f"5xx={resumen['tasa_5xx_pct']}% ({resumen['errores_5xx']})"
            )

        recursos = muestreador.detener() if muestreador is not None else {}
        muestras = muestreador.muestras_totales if muestreador is not None else 0

        reporte_md = generar_reporte_markdown(
            fecha_utc=fecha_utc,
            base_url=base_url,
            concurrencia=args.concurrencia,
            duracion_s=args.duracion,
            resultados=resultados,
            recursos=recursos,
            muestras_recursos=muestras,
            otlp_activo=bool(args.otlp_http_url),
        )
        print()
        print(reporte_md)

        if args.salida_md:
            ruta_md = Path(args.salida_md)
            ruta_md.parent.mkdir(parents=True, exist_ok=True)
            ruta_md.write_text(reporte_md, encoding="utf-8")
            print(f"[OK] Reporte Markdown guardado en {ruta_md}")

        if args.salida_json:
            ruta_json = Path(args.salida_json)
            ruta_json.parent.mkdir(parents=True, exist_ok=True)
            ruta_json.write_text(
                json.dumps(
                    {
                        "fecha_utc": fecha_utc,
                        "concurrencia": args.concurrencia,
                        "duracion_s": args.duracion,
                        "resultados": resultados,
                        "recursos": recursos,
                    },
                    indent=2,
                    ensure_ascii=False,
                ),
                encoding="utf-8",
            )
            print(f"[OK] Datos JSON guardados en {ruta_json}")

        hay_5xx = any(r["errores_5xx"] > 0 for r in resultados)
        hay_errores = any((r["errores_4xx"] + r["errores_5xx"] + r["errores_transporte"]) > 0 for r in resultados)
        if hay_5xx or hay_errores:
            print("[WARN] Se registraron errores durante la carga; revisar el reporte.", file=sys.stderr)
            return 1
        return 0
    finally:
        if muestreador is not None and muestreador._thread and muestreador._thread.is_alive():
            muestreador.detener()
        if oidc is not None:
            oidc.detener()


def main() -> int:
    args = parsear_args()
    try:
        return asyncio.run(ejecutar_async(args))
    except Exception as exc:  # noqa: BLE001
        print(f"[ERROR] Falló la prueba de carga: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
