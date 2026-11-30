#!/usr/bin/env python3
"""Run the M8 mixed k6 load suite against already-running containers."""

import argparse
import codecs
import errno
import io
import json
import os
import re
import select
import shutil
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from uuid import UUID, uuid4

try:
    import fcntl
    import pty
    import termios
except ImportError:  # pragma: no cover - non-POSIX fallback
    fcntl = None
    pty = None
    termios = None


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).resolve().parent / 'mixed.js'
SCENARIOS = (
    ('A - Base', 50),
    ('B - Intermedio', 100),
    ('C - Alto', 500),
    ('D - Extremo', 1000),
)
DEFAULT_STEADY_SECONDS = 45
DEFAULT_TOKEN_URL = 'http://localhost:8080/realms/ds-2026-realm/protocol/openid-connect/token'
DEFAULT_CLIENT_ID = 'grupo-07'
APP_CONTAINERS = ('m8-notificaciones-api', 'm8-postgres', 'm8-rabbitmq', 'm8-redis', 'm8-mailpit')
POSTGRES_CONTAINER = 'm8-postgres'


def read_dotenv(path):
    values = {}
    if not path.is_file():
        return values
    for raw_line in path.read_text(encoding='utf-8').splitlines():
        line = raw_line.strip()
        if not line or line.startswith('#') or '=' not in line:
            continue
        key, value = line.split('=', 1)
        key = key.strip()
        value = value.strip()
        if len(value) >= 2 and value[0] == value[-1] and value[0] in ('"', "'"):
            value = value[1:-1]
        if key:
            values[key] = value
    return values


def resolve_settings(args, dotenv, environ):
    def get(key, default=''):
        val = environ.get(key)
        return val if val not in (None, '') else dotenv.get(key, default)

    api_port = get('API_PORT', '8088')
    base_url = (args.base_url or get('BASE_URL') or f'http://localhost:{api_port}').rstrip('/')
    token_url = get('KEYCLOAK_TOKEN_URL', DEFAULT_TOKEN_URL)
    client_id = get('KEYCLOAK_CLIENT_ID', DEFAULT_CLIENT_ID)
    client_secret = get('KEYCLOAK_CLIENT_SECRET', '')
    steady_raw = get('PERF_STEADY_SECONDS', str(DEFAULT_STEADY_SECONDS))
    try:
        steady_seconds = int(steady_raw)
    except ValueError:
        steady_seconds = 0
    if steady_seconds < 1:
        raise RuntimeError('PERF_STEADY_SECONDS must be a positive integer.')
    return {
        'base_url': base_url,
        'token_url': token_url,
        'client_id': client_id,
        'client_secret': client_secret,
        'steady_seconds': steady_seconds,
    }


def _no_proxy_opener():
    return urllib.request.build_opener(urllib.request.ProxyHandler({}))


def check_api_health(base_url):
    url = f'{base_url}/health'
    request = urllib.request.Request(url, method='GET')
    try:
        with _no_proxy_opener().open(request, timeout=5) as response:
            status = response.status
    except urllib.error.HTTPError as err:
        raise RuntimeError(f'M8 API health check at {url} failed (HTTP {err.code}).') from None
    except (urllib.error.URLError, OSError, TimeoutError):
        raise RuntimeError(f'M8 API is not reachable at {url}. Start the stack with "docker compose up" first.') from None
    if status != 200:
        raise RuntimeError(f'M8 API health check at {url} returned HTTP {status}.')


def fetch_access_token(token_url, client_id, client_secret):
    if not client_secret:
        raise RuntimeError(f'Set KEYCLOAK_CLIENT_SECRET for {client_id} in .env or the environment.')
    body = urllib.parse.urlencode({
        'grant_type': 'client_credentials',
        'client_id': client_id,
        'client_secret': client_secret,
    }).encode('utf-8')
    request = urllib.request.Request(
        token_url,
        data=body,
        headers={'Content-Type': 'application/x-www-form-urlencoded'},
        method='POST',
    )
    try:
        with _no_proxy_opener().open(request, timeout=10) as response:
            status = response.status
            payload = response.read().decode('utf-8', errors='replace')
    except urllib.error.HTTPError as err:
        raise RuntimeError(
            f"Keycloak rejected client '{client_id}' token request (HTTP {err.code}). Check KEYCLOAK_CLIENT_SECRET in .env."
        ) from None
    except (urllib.error.URLError, OSError, TimeoutError):
        raise RuntimeError(f'Could not reach Keycloak at {token_url}.') from None
    if status != 200:
        raise RuntimeError(f"Keycloak rejected client '{client_id}' token request (HTTP {status}).")
    try:
        token = json.loads(payload)['access_token']
    except (ValueError, KeyError, TypeError):
        token = None
    if not isinstance(token, str) or not token or any(c.isspace() for c in token):
        raise RuntimeError('Keycloak did not return a valid access_token.')
    return token


def _parse_pct(raw):
    if not isinstance(raw, str):
        return None
    cleaned = raw.strip().rstrip('%')
    try:
        return float(cleaned)
    except ValueError:
        return None


def sample_docker_stats(containers=APP_CONTAINERS):
    if not shutil.which('docker'):
        return {}
    try:
        result = subprocess.run(
            ['docker', 'stats', '--no-stream', '--format', '{{json .}}', *containers],
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=10,
            check=False,
        )
    except (OSError, subprocess.TimeoutExpired):
        return {}
    if result.returncode != 0:
        return {}
    samples = {}
    for line in result.stdout.splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            item = json.loads(line)
        except ValueError:
            continue
        name = item.get('Name')
        if not name:
            continue
        samples[name] = {
            'cpu_pct': _parse_pct(item.get('CPUPerc')),
            'mem_pct': _parse_pct(item.get('MemPerc')),
            'mem_usage': item.get('MemUsage'),
            'net_io': item.get('NetIO'),
        }
    return samples


class ResourceSampler:
    def __init__(self, containers=APP_CONTAINERS, interval=5.0):
        self._containers = containers
        self._interval = interval
        self._stop = threading.Event()
        self._records = {}
        self._thread = None

    def start(self):
        self._sample_once()
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()

    def _sample_once(self):
        snapshot = sample_docker_stats(self._containers)
        for name, data in snapshot.items():
            bucket = self._records.setdefault(name, {'cpus': [], 'mems': [], 'mem_last': None, 'net_io_last': None})
            if data['cpu_pct'] is not None:
                bucket['cpus'].append(data['cpu_pct'])
            if data['mem_pct'] is not None:
                bucket['mems'].append(data['mem_pct'])
            if data['mem_usage'] is not None:
                bucket['mem_last'] = data['mem_usage']
            if data['net_io'] is not None:
                bucket['net_io_last'] = data['net_io']

    def _run(self):
        while not self._stop.wait(self._interval):
            self._sample_once()

    def stop(self):
        self._stop.set()
        if self._thread is not None:
            self._thread.join(timeout=5)
        summary = {}
        for name, bucket in self._records.items():
            cpus = bucket['cpus']
            mems = bucket['mems']
            summary[name] = {
                'samples': max(len(cpus), len(mems)),
                'cpu_avg_pct': round(sum(cpus) / len(cpus), 2) if cpus else None,
                'cpu_max_pct': round(max(cpus), 2) if cpus else None,
                'mem_max_pct': round(max(mems), 2) if mems else None,
                'mem_last': bucket['mem_last'],
                'net_io_last': bucket['net_io_last'],
            }
        return summary


def query_notification_metrics(recipient_id, container=POSTGRES_CONTAINER):
    """Query read-only notification counts for one phase recipient from PostgreSQL."""
    try:
        recipient_uuid = str(UUID(recipient_id))
    except (ValueError, TypeError, AttributeError):
        return None
    if not shutil.which('docker'):
        return None
    sql = (
        'SELECT '
        'COUNT(*), '
        'COUNT(*) FILTER (WHERE "Estado" = \'ENVIADA\'), '
        'COUNT(*) FILTER (WHERE "Estado" = \'FALLIDA\'), '
        'COUNT(*) FILTER (WHERE "Estado" = \'PENDIENTE\'), '
        'COUNT(*) FILTER (WHERE "Estado" IN (\'ENVIADA\', \'FALLIDA\') AND "Intentos" > 1) '
        'FROM "Notificaciones" '
        f'WHERE "DestinatarioId" = \'{recipient_uuid}\' AND "Origen" = \'MANUAL\';'
    )
    try:
        result = subprocess.run(
            ['docker', 'exec', container, 'sh', '-c', 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -At -F "|" -c "$1"', '_', sql],
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=10,
            check=False,
        )
    except (OSError, subprocess.TimeoutExpired):
        return None
    if result.returncode != 0:
        return None
    parts = result.stdout.strip().splitlines()
    if not parts:
        return None
    fields = parts[-1].split('|')
    if len(fields) != 5:
        return None
    try:
        total, sent, failed, pending, retried = (int(field) for field in fields)
    except ValueError:
        return None
    processed = sent + failed
    return {
        'total': total,
        'processed': processed,
        'sent': sent,
        'failed': failed,
        'pending': pending,
        'retried': retried,
        'success_rate_percent': round(sent / processed * 100, 2) if processed > 0 else None,
        'retry_rate_percent': round(retried / processed * 100, 2) if processed > 0 else None,
    }


_ANSI_RE = re.compile(r'\x1b(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\))')


def strip_ansi(text):
    return _ANSI_RE.sub('', text).replace('\r\n', '\n')


def _stdout_is_tty():
    try:
        return bool(sys.stdout.isatty() and sys.stdout.fileno() >= 0)
    except (AttributeError, io.UnsupportedOperation, OSError, ValueError):
        return False


def _use_color():
    return _stdout_is_tty() and not os.environ.get('NO_COLOR')


def _copy_winsize(src_fd, dst_fd):
    if fcntl is None or termios is None:
        return
    try:
        winsize = fcntl.ioctl(src_fd, termios.TIOCGWINSZ, b'\x00' * 8)
        fcntl.ioctl(dst_fd, termios.TIOCSWINSZ, winsize)
    except OSError:
        pass


def format_phase_banner(scenario_name, vus, steady_seconds, *, color=False):
    detail = '1 VU' if vus is None else f'{vus} VUs, {steady_seconds}s steady'
    line = f'=== {scenario_name} ({detail}) ==='
    if color:
        return f'\n\x1b[1;36m{line}\x1b[0m'
    return f'\n{line}'


def _split_incomplete_ansi(text):
    idx = text.rfind('\x1b')
    if idx != -1 and _ANSI_RE.match(text, idx) is None:
        return text[:idx], text[idx:]
    return text, ''


def _run_k6_pty(command, env, log_path, *, cwd=ROOT, timeout=300, stdout_buffer=None):
    if pty is None:
        raise RuntimeError('PTY support is unavailable on this platform.')

    pty_env = dict(env)
    if pty_env.get('TERM') in (None, '', 'dumb'):
        pty_env['TERM'] = 'xterm-256color'

    if stdout_buffer is None:
        stdout_buffer = getattr(sys.stdout, 'buffer', None)
    sys.stdout.flush()

    master_fd, slave_fd = pty.openpty()
    proc = None
    decoder = codecs.getincrementaldecoder('utf-8')('replace')
    pending_ansi = ''
    try:
        try:
            if _stdout_is_tty():
                _copy_winsize(sys.stdout.fileno(), slave_fd)
            proc = subprocess.Popen(
                command,
                cwd=cwd,
                env=pty_env,
                stdin=subprocess.DEVNULL,
                stdout=slave_fd,
                stderr=slave_fd,
                close_fds=True,
            )
        finally:
            os.close(slave_fd)

        deadline = time.monotonic() + timeout
        with log_path.open('w', encoding='utf-8') as log_stream:
            while True:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    proc.kill()
                    proc.wait()
                    raise subprocess.TimeoutExpired(command, timeout)
                readable, _, _ = select.select([master_fd], [], [], min(0.25, remaining))
                if not readable:
                    if proc.poll() is not None:
                        break
                    continue
                try:
                    chunk = os.read(master_fd, 4096)
                except OSError as err:
                    if err.errno == errno.EIO:
                        break
                    raise
                if not chunk:
                    break
                if stdout_buffer is not None:
                    stdout_buffer.write(chunk)
                    stdout_buffer.flush()
                decoded = pending_ansi + decoder.decode(chunk, final=False)
                ready, pending_ansi = _split_incomplete_ansi(decoded)
                if ready:
                    log_stream.write(strip_ansi(ready))
                    log_stream.flush()

            tail = pending_ansi + decoder.decode(b'', final=True)
            if tail:
                log_stream.write(strip_ansi(tail))
                log_stream.flush()
        return proc.wait()
    except KeyboardInterrupt:
        if proc is not None and proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
        raise
    finally:
        os.close(master_fd)


def run_k6(k6_bin, phase, vus, access_token, base_url, recipient_id, output, base_env):
    env = dict(base_env)
    env.pop('KEYCLOAK_CLIENT_SECRET', None)
    env['ACCESS_TOKEN'] = access_token
    env['BASE_URL'] = base_url
    env['RECIPIENT_ID'] = recipient_id
    env['PERF_VUS'] = str(vus) if vus is not None else ''

    command = [
        k6_bin,
        'run',
        '--no-usage-report',
        f'--summary-export={output / f"{phase}.json"}',
    ]
    if vus is None:
        command += ['--vus', '1', '--iterations', '1']

    log_path = output / f'{phase}.log'
    if _stdout_is_tty() and pty is not None:
        command.append(str(SCRIPT))
        return _run_k6_pty(command, env, log_path, cwd=ROOT, timeout=300)

    command += ['--quiet', str(SCRIPT)]
    with log_path.open('w', encoding='utf-8') as stream:
        result = subprocess.run(
            command,
            cwd=ROOT,
            env=env,
            stdout=stream,
            stderr=subprocess.STDOUT,
            timeout=300,
            check=False,
        )
    if log_path.is_file():
        sys.stdout.write(strip_ansi(log_path.read_text(encoding='utf-8', errors='replace')))
        sys.stdout.flush()
    return result.returncode


def now():
    return datetime.now(timezone.utc).isoformat(timespec='seconds')


def measure(output, phase, steady_seconds):
    try:
        metrics = json.loads((output / f'{phase}.json').read_text(encoding='utf-8'))['metrics']
        get = lambda metric, key: metrics.get(metric, {}).get(key)
        attempts = get('plateau_requests', 'count')
        errors = get('plateau_errors', 'value')
        pending = get('notification_backlog', 'value')
        latency_keys = {
            'avg': get('plateau_latency', 'avg'),
            'p50': get('plateau_latency', 'med'),
            'p90': get('plateau_latency', 'p(90)'),
            'p95': get('plateau_latency', 'p(95)'),
            'p99': get('plateau_latency', 'p(99)'),
            'max': get('plateau_latency', 'max'),
        }
        latency_ms = latency_keys if any(v is not None for v in latency_keys.values()) else None
        qr_total_count = get('qr_generation_total', 'count')
        qr_success_count = get('qr_generation_success', 'count')
        if isinstance(qr_total_count, int) and isinstance(qr_success_count, int):
            qr_generation = {
                'total': qr_total_count,
                'succeeded': qr_success_count,
                'failed': max(0, qr_total_count - qr_success_count),
                'success_rate_percent': round(qr_success_count / qr_total_count * 100, 2) if qr_total_count > 0 else None,
            }
        else:
            qr_passes = get('qr_generation_success', 'passes')
            qr_fails = get('qr_generation_success', 'fails')
            qr_value = get('qr_generation_success', 'value')
            qr_total = qr_passes + qr_fails if isinstance(qr_passes, int) and isinstance(qr_fails, int) else None
            qr_generation = (
                {
                    'total': qr_total,
                    'succeeded': qr_passes,
                    'failed': qr_fails,
                    'success_rate_percent': round(qr_value * 100, 2) if qr_value is not None else None,
                }
                if qr_value is not None or qr_total is not None
                else None
            )
        return {
            'iterations': get('iterations', 'count'),
            'journey_success_rate': get('journey_completed', 'value'),
            'requests_per_second': attempts / steady_seconds if attempts is not None else None,
            'successful_requests_per_second': (
                attempts * (1 - errors) / steady_seconds
                if attempts is not None and errors is not None
                else None
            ),
            'http_error_rate': errors,
            'http_error_percent': errors * 100 if errors is not None else None,
            'latency_ms': latency_ms,
            'notification_backlog': None if pending == -1 else pending,
            'module_metrics': {
                'qr_generation': qr_generation,
                'notifications': None,
            },
        }
    except (OSError, KeyError, ValueError, TypeError, AttributeError):
        raise RuntimeError(f'Missing or invalid k6 summary for {phase}.') from None


def _fmt(value, digits=2, suffix=''):
    if value is None:
        return '-'
    return f'{value:.{digits}f}{suffix}'


def format_summary_markdown(report):
    lines = [
        f"# k6 Load Suite Report ({report['campaign']})",
        '',
        f"- **Status:** {report['status']}",
        f"- **Target:** `{report['base_url']}`",
        f"- **Steady window:** {report['steady_seconds']}s",
        '',
        '| Scenario | VUs | Iters | Journey OK | RPS (OK RPS) | Error % | Avg ms | p50 ms | p90 ms | p95 ms | p99 ms | Max ms | Backlog |',
        '| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |',
    ]
    for run in report['runs']:
        lat = run.get('latency_ms') or {}
        journey = _fmt(run.get('journey_success_rate') * 100, 1, '%') if run.get('journey_success_rate') is not None else '-'
        rps = _fmt(run.get('requests_per_second'), 1)
        ok_rps = _fmt(run.get('successful_requests_per_second'), 1)
        rps_cell = f'{rps} ({ok_rps})' if rps != '-' else '-'
        err_pct = _fmt(run.get('http_error_percent'), 2, '%')
        backlog = str(run['notification_backlog']) if run.get('notification_backlog') is not None else '-'
        lines.append(
            f"| {run['scenario']} | {run['vus']} | {run.get('iterations', '-')} | {journey} | {rps_cell} | {err_pct} | "
            f"{_fmt(lat.get('avg'))} | {_fmt(lat.get('p50'))} | {_fmt(lat.get('p90'))} | "
            f"{_fmt(lat.get('p95'))} | {_fmt(lat.get('p99'))} | {_fmt(lat.get('max'))} | {backlog} |"
        )
    module_runs = [run for run in report['runs'] if run.get('module_metrics')]
    if module_runs:
        lines.extend([
            '',
            '## Module Metrics',
            '',
            '| Scenario | VUs | QR Success % | Notif Success % | Notif Retry % | Notif Pending / Total |',
            '| --- | ---: | ---: | ---: | ---: | ---: |',
        ])
        for run in module_runs:
            mm = run['module_metrics']
            qr = mm.get('qr_generation') or {}
            notif = mm.get('notifications') or {}
            qr_pct = _fmt(qr.get('success_rate_percent'), 2, '%')
            qr_cell = f"{qr_pct} ({qr['succeeded']}/{qr['total']})" if qr_pct != '-' and qr.get('total') is not None else qr_pct
            notif_pct = _fmt(notif.get('success_rate_percent'), 2, '%')
            notif_cell = (
                f"{notif_pct} ({notif['sent']}/{notif['processed']})"
                if notif_pct != '-' and notif.get('processed') is not None
                else notif_pct
            )
            retry_pct = _fmt(notif.get('retry_rate_percent'), 2, '%')
            retry_cell = (
                f"{retry_pct} ({notif['retried']}/{notif['processed']})"
                if retry_pct != '-' and notif.get('processed') is not None
                else retry_pct
            )
            pending_total = (
                f"{notif['pending']} / {notif['total']}"
                if notif.get('pending') is not None and notif.get('total') is not None
                else '-'
            )
            lines.append(
                f"| {run['scenario']} | {run['vus']} | {qr_cell} | {notif_cell} | {retry_cell} | {pending_total} |"
            )
    resource_runs = [run for run in report['runs'] if run.get('resources')]
    if resource_runs:
        lines.extend([
            '',
            '## Container Resources (docker stats)',
            '',
            '| Scenario | Container | CPU Avg % | CPU Max % | Mem Max % | Mem Last | Net I/O |',
            '| --- | --- | ---: | ---: | ---: | --- | --- |',
        ])
        for run in resource_runs:
            for container, stats in sorted(run['resources'].items()):
                lines.append(
                    f"| {run['scenario']} | {container} | {_fmt(stats.get('cpu_avg_pct'))} | "
                    f"{_fmt(stats.get('cpu_max_pct'))} | {_fmt(stats.get('mem_max_pct'))} | "
                    f"{stats.get('mem_last') or '-'} | {stats.get('net_io_last') or '-'} |"
                )
    if report.get('error'):
        lines.extend(['', f"**Error:** {report['error']}"])
    return '\n'.join(lines) + '\n'


def save_report(output, report):
    report_tmp = output / 'report.tmp'
    report_tmp.write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    report_tmp.replace(output / 'report.json')

    summary_tmp = output / 'summary.tmp'
    summary_tmp.write_text(format_summary_markdown(report), encoding='utf-8')
    summary_tmp.replace(output / 'summary.md')


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--smoke-only', action='store_true', help='run one 4-step smoke iteration without the four load levels')
    parser.add_argument('--base-url', help='override the running M8 API base URL (default: http://localhost:8088)')
    args = parser.parse_args(argv)

    k6_bin = shutil.which('k6')
    if not k6_bin:
        print('k6 binary not found in PATH.', file=sys.stderr)
        return 1

    campaign = f'm8-k6-{uuid4().hex[:12]}'
    output = ROOT / '.k6-results' / campaign
    output.parent.mkdir(mode=0o700, exist_ok=True)
    output.mkdir(mode=0o700)

    dotenv = read_dotenv(ROOT / '.env')
    report = {
        'campaign': campaign,
        'base_url': '',
        'steady_seconds': DEFAULT_STEADY_SECONDS,
        'status': 'partial',
        'runs': [],
    }
    print(f'Results: {output}', flush=True)

    try:
        settings = resolve_settings(args, dotenv, os.environ)
        report['base_url'] = settings['base_url']
        report['steady_seconds'] = settings['steady_seconds']

        check_api_health(settings['base_url'])
        if not settings['client_secret']:
            raise RuntimeError(f"Set KEYCLOAK_CLIENT_SECRET for {settings['client_id']} in .env or the environment.")

        phases = [('Smoke', None, 'smoke')]
        if not args.smoke_only:
            phases.extend((label, vus, f'{vus}-vus') for label, vus in SCENARIOS)

        for scenario_name, vus, phase in phases:
            print(
                format_phase_banner(scenario_name, vus, settings['steady_seconds'], color=_use_color()),
                flush=True,
            )
            access_token = fetch_access_token(
                settings['token_url'],
                settings['client_id'],
                settings['client_secret'],
            )
            recipient_id = str(uuid4())
            sampler = ResourceSampler() if vus is not None else None
            if sampler is not None:
                sampler.start()
            started = now()
            try:
                code = run_k6(k6_bin, phase, vus, access_token, settings['base_url'], recipient_id, output, os.environ)
            finally:
                resources = sampler.stop() if sampler is not None else {}

            entry = {
                'scenario': scenario_name,
                'phase': phase,
                'vus': vus or 1,
                'started_at': started,
                'finished_at': now(),
                'exit_code': code,
            }
            if resources:
                entry['resources'] = resources
            report['runs'].append(entry)
            if code != 0:
                raise RuntimeError(f'{phase} failed (k6 exit {code}). See {phase}.log.')
            entry.update(measure(output, phase, settings['steady_seconds']))
            entry['module_metrics']['notifications'] = query_notification_metrics(recipient_id)
            if vus is None and (entry['iterations'] != 1 or entry['journey_success_rate'] != 1):
                raise RuntimeError('Smoke did not complete the 4-step journey. No measured load was started.')
            if vus is not None and (
                entry['journey_success_rate'] is None
                or entry['requests_per_second'] is None
                or entry['http_error_rate'] is None
                or entry['latency_ms'] is None
                or entry['latency_ms'].get('p95') is None
            ):
                raise RuntimeError(f'{phase} has missing plateau or journey metrics. See {phase}.json.')
            save_report(output, report)
        report['status'] = 'complete'
    except (OSError, RuntimeError, subprocess.TimeoutExpired, KeyboardInterrupt) as error:
        report['error'] = (
            f'Interrupted while running {campaign}.'
            if isinstance(error, KeyboardInterrupt)
            else f'Timed out while running {campaign}; see the phase logs.'
            if isinstance(error, subprocess.TimeoutExpired)
            else str(error)
        )
        print(report['error'], file=sys.stderr)
    finally:
        save_report(output, report)

    print(format_summary_markdown(report), flush=True)
    print(f'Report: {output / "report.json"}', flush=True)
    print(f'Summary: {output / "summary.md"}', flush=True)
    return 0 if report['status'] == 'complete' else 1


if __name__ == '__main__':
    sys.exit(main())
