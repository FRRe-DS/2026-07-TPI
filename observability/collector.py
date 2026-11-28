"""Arranca el Collector con la configuración OTLP de Grafana Cloud."""

import json
import os
import pwd
import re
import subprocess
import sys
from urllib.parse import unquote, urlsplit


def build_config(env):
    protocol = env.get('OTEL_EXPORTER_OTLP_PROTOCOL')
    if protocol not in ('http/protobuf', 'grpc'):
        raise ValueError('OTEL_EXPORTER_OTLP_PROTOCOL: usá http/protobuf o grpc')
    endpoint = env.get('OTEL_EXPORTER_OTLP_ENDPOINT', '')
    if protocol == 'grpc' and '://' not in endpoint:
        endpoint = f'https://{endpoint}'
    try:
        url = urlsplit(endpoint)
        if (url.scheme != 'https' or not url.hostname or '@' in url.netloc
                or url.query or url.fragment or any(c.isspace() for c in endpoint)):
            raise ValueError
        port = url.port
        if protocol == 'grpc' and url.path not in ('', '/'):
            raise ValueError
    except ValueError:
        raise ValueError('OTEL_EXPORTER_OTLP_ENDPOINT: indicá un destino OTLP válido con TLS') from None

    headers = {}
    for item in env.get('OTEL_EXPORTER_OTLP_HEADERS', '').split(','):
        name, sep, value = item.partition('=')
        name = name.strip().lower()
        value = unquote(value.strip())
        if (not sep or not re.fullmatch(r'[0-9a-z!#$%&\'*+.^_`|~-]+', name)
                or not re.fullmatch(r'[ -~]+', value) or name in headers):
            raise ValueError('OTEL_EXPORTER_OTLP_HEADERS: usá pares clave=valor separados por comas')
        headers[name] = value

    exporter = 'otlphttp' if protocol == 'http/protobuf' else 'otlp'
    if protocol == 'grpc' and port is None:
        endpoint = f'{url.netloc}:443'
    elif protocol == 'grpc':
        endpoint = url.netloc
    return {
        'receivers': {'otlp': {'protocols': {
            'grpc': {'endpoint': '0.0.0.0:4317'}, 'http': {'endpoint': '0.0.0.0:4318'},
        }}},
        'processors': {'batch': {}},
        'exporters': {exporter: {'endpoint': endpoint, 'headers': headers}},
        'service': {'pipelines': {signal: {
            'receivers': ['otlp'], 'processors': ['batch'], 'exporters': [exporter],
        } for signal in ('traces', 'metrics', 'logs')}},
    }


def main():
    try:
        config = build_config(os.environ)
    except ValueError as error:
        sys.exit(str(error))

    sampler_env = {k: v for k, v in os.environ.items() if not k.startswith('OTEL_EXPORTER_')}
    subprocess.Popen([sys.executable, '-B', 'sampler.py', '--docker-project',
                      os.environ['M8_METRICS_COMPOSE_PROJECT'], '--port', '4318'], env=sampler_env)
    # No escribir la configuración con credenciales en disco ni pasarla por argv.
    os.environ['M8_COLLECTOR_CONFIG'] = json.dumps(config).replace('$', '$$')
    # Solo el muestreador necesita los permisos del socket de Docker.
    if os.getuid() == 0:
        nobody = pwd.getpwnam('nobody')
        os.setgroups([])
        os.setgid(nobody.pw_gid)
        os.setuid(nobody.pw_uid)
    command = '/usr/local/bin/otelcol'
    os.execv(command, [command, '--config=env:M8_COLLECTOR_CONFIG'])


if __name__ == '__main__':
    main()
