import io
import json
import subprocess
import sys
import tempfile
import unittest
import urllib.error
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest.mock import patch
from urllib.parse import parse_qs
from uuid import UUID

import run_suite


class _FakeHttpResponse:
    def __init__(self, status, payload=b''):
        self.status = status
        self._payload = payload

    def read(self):
        return self._payload

    def __enter__(self):
        return self

    def __exit__(self, *_):
        return False


class RunnerTests(unittest.TestCase):
    def run_campaign(
        self,
        argv=(),
        *,
        env=None,
        dotenv_text=None,
        health_ok=True,
        token_status=200,
        smoke_rate=1,
        db_ok=True,
    ):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            secret = 'synthetic +&$secret'
            bearer = 'synthetic-bearer-token'
            if dotenv_text is None:
                dotenv_text = f'# comment\nKEYCLOAK_CLIENT_SECRET="{secret}"\nAPI_PORT=8088\n'
            if dotenv_text:
                (root / '.env').write_text(dotenv_text, encoding='utf-8')

            http_calls = []
            subprocess_calls = []

            test_case = self

            class FakeOpener:
                def open(self, request, timeout=None):
                    url = request.full_url
                    method = request.get_method()
                    http_calls.append((method, url, request.data, timeout))
                    if url.endswith('/health'):
                        if not health_ok:
                            raise urllib.error.URLError('connection refused')
                        return _FakeHttpResponse(200, b'{"status":"Healthy"}')
                    if url.endswith('/protocol/openid-connect/token'):
                        parsed = parse_qs(request.data.decode('utf-8'))
                        expected_secret = (env or {}).get('KEYCLOAK_CLIENT_SECRET') or secret
                        test_case.assertEqual(parsed, {
                            'grant_type': ['client_credentials'],
                            'client_id': ['grupo-07'],
                            'client_secret': [expected_secret],
                        })
                        if token_status != 200:
                            raise urllib.error.HTTPError(
                                url, token_status, 'Unauthorized', {},
                                io.BytesIO(json.dumps({'error_description': secret}).encode('utf-8')),
                            )
                        return _FakeHttpResponse(200, json.dumps({'access_token': bearer}).encode('utf-8'))
                    raise AssertionError(f'Unexpected HTTP call: {method} {url}')

            def fake_run(cmd, *, cwd=None, env=None, stdout=None, stderr=None, timeout=None, text=None, check=None):
                subprocess_calls.append((cmd, env))
                if cmd[0] == 'docker' and cmd[1] == 'stats':
                    self.assertEqual(cmd[:3], ['docker', 'stats', '--no-stream'])
                    line = json.dumps({
                        'Name': 'm8-notificaciones-api',
                        'CPUPerc': '42.50%',
                        'MemPerc': '12.30%',
                        'MemUsage': '120MiB / 1GiB',
                        'NetIO': '1.2MB / 850kB',
                    })
                    return subprocess.CompletedProcess(cmd, 0, f'{line}\n')
                if cmd[0] == 'docker' and cmd[1] == 'exec':
                    self.assertEqual(cmd[2], 'm8-postgres')
                    if not db_ok:
                        return subprocess.CompletedProcess(cmd, 1, '')
                    return subprocess.CompletedProcess(cmd, 0, '250|180|20|50|10\n')
                self.assertEqual(cmd[0], '/usr/bin/k6')
                self.assertEqual(cwd, root)
                self.assertFalse(check)
                self.assertEqual(env['ACCESS_TOKEN'], bearer)
                self.assertEqual(str(UUID(env['RECIPIENT_ID'])), env['RECIPIENT_ID'])
                self.assertNotIn('KEYCLOAK_CLIENT_SECRET', env)
                self.assertNotIn(bearer, ' '.join(cmd))
                self.assertNotIn(secret, ' '.join(cmd))

                export_arg = next(arg for arg in cmd if arg.startswith('--summary-export='))
                export_path = Path(export_arg.split('=', 1)[1])
                phase = export_path.stem
                metrics = {
                    'iterations': {'count': 1 if phase == 'smoke' else 450},
                    'qr_generation_total': {'count': 1 if phase == 'smoke' else 450},
                    'qr_generation_success': {'count': 1 if phase == 'smoke' else 441},
                    'notifications_total': {'count': 1 if phase == 'smoke' else 441},
                    'notifications_success': {'count': 1 if phase == 'smoke' else 430},
                    'notifications_retried': {'count': 0 if phase == 'smoke' else 5},
                    'journey_completed': {'value': smoke_rate if phase == 'smoke' else 0.98},
                    'notification_backlog': {'value': 0 if phase == 'smoke' else 2},
                }
                if phase != 'smoke':
                    metrics.update({
                        'plateau_requests': {'count': 90},
                        'plateau_errors': {'value': 0.1},
                        'plateau_latency': {
                            'avg': 3.5,
                            'med': 2.1,
                            'p(90)': 6.4,
                            'p(95)': 8.2,
                            'p(99)': 12.0,
                            'max': 25.0,
                        },
                    })
                export_path.write_text(json.dumps({'metrics': metrics}), encoding='utf-8')
                stdout.write('k6 synthetic output\n')
                return subprocess.CompletedProcess(cmd, 0)

            base_env = {'PATH': '/usr/bin'}
            if env:
                base_env.update(env)

            with (
                patch.object(run_suite, 'ROOT', root),
                patch.object(run_suite.shutil, 'which', side_effect=lambda name: f'/usr/bin/{name}'),
                patch.object(run_suite.urllib.request, 'build_opener', return_value=FakeOpener()),
                patch.object(run_suite.subprocess, 'run', side_effect=fake_run),
                patch.dict(run_suite.os.environ, base_env, clear=True),
            ):
                out, err = io.StringIO(), io.StringIO()
                with redirect_stdout(out), redirect_stderr(err):
                    exit_code = run_suite.main(argv)

            report_path, = root.glob('.k6-results/*/report.json')
            summary_path = report_path.parent / 'summary.md'
            self.assertTrue(summary_path.is_file())
            self.last_stdout = out.getvalue()
            self.last_stderr = err.getvalue()
            for artifact in (self.last_stdout, self.last_stderr, *(p.read_text(encoding='utf-8') for p in report_path.parent.iterdir())):
                self.assertNotIn(secret, artifact)
                self.assertNotIn(bearer, artifact)

            return exit_code, http_calls, subprocess_calls, json.loads(report_path.read_text(encoding='utf-8')), summary_path.read_text(encoding='utf-8')

    def test_dotenv_parsing_and_environment_precedence(self):
        with tempfile.TemporaryDirectory() as temporary:
            dotenv_file = Path(temporary) / '.env'
            dotenv_file.write_text("# comment\nKEYCLOAK_CLIENT_SECRET='from-dotenv'\nAPI_PORT=9090\n", encoding='utf-8')
            dotenv = run_suite.read_dotenv(dotenv_file)
            self.assertEqual(dotenv['KEYCLOAK_CLIENT_SECRET'], 'from-dotenv')
            args = type('Args', (), {'base_url': None})()
            settings = run_suite.resolve_settings(args, dotenv, {'KEYCLOAK_CLIENT_SECRET': 'from-env'})
            self.assertEqual(settings['client_secret'], 'from-env')
            self.assertEqual(settings['base_url'], 'http://localhost:9090')
            self.assertEqual(settings['client_id'], 'grupo-07')

    def test_full_campaign_runs_host_k6_and_records_metrics_and_resources(self):
        exit_code, http_calls, subprocess_calls, report, summary = self.run_campaign()
        self.assertEqual(exit_code, 0)
        self.assertEqual(report['status'], 'complete')
        self.assertEqual(report['base_url'], 'http://localhost:8088')
        self.assertEqual(http_calls[0][:2], ('GET', 'http://localhost:8088/health'))
        self.assertEqual(sum(1 for _, url, _, _ in http_calls if url.endswith('/token')), 5)

        k6_calls = [cmd for cmd, _ in subprocess_calls if cmd[0] == '/usr/bin/k6']
        self.assertEqual(len(k6_calls), 5)
        self.assertTrue(all(cmd[0] != 'docker' or cmd[1] != 'compose' for cmd, _ in subprocess_calls))
        self.assertIn('--iterations', k6_calls[0])
        for cmd in k6_calls:
            self.assertIn('--quiet', cmd)
            self.assertLess(cmd.index('--quiet'), len(cmd) - 1)
        self.assertIn('Smoke (1 VU)', self.last_stdout)
        self.assertIn('D - Extremo (1000 VUs, 45s steady)', self.last_stdout)
        self.assertIn('k6 synthetic output', self.last_stdout)

        k6_envs = [env for cmd, env in subprocess_calls if cmd[0] == '/usr/bin/k6']
        self.assertEqual([env['PERF_VUS'] for env in k6_envs], ['', '50', '100', '500', '1000'])

        self.assertEqual([run['vus'] for run in report['runs']], [1, 50, 100, 500, 1000])
        last = report['runs'][-1]
        self.assertEqual(last['requests_per_second'], 2.0)
        self.assertEqual(last['successful_requests_per_second'], 1.8)
        self.assertAlmostEqual(last['http_error_percent'], 10.0)
        self.assertEqual(last['latency_ms'], {
            'avg': 3.5, 'p50': 2.1, 'p90': 6.4, 'p95': 8.2, 'p99': 12.0, 'max': 25.0,
        })
        self.assertEqual(last['notification_backlog'], 2)
        self.assertEqual(last['module_metrics'], {
            'qr_generation': {
                'total': 450,
                'succeeded': 441,
                'failed': 9,
                'success_rate_percent': 98.0,
            },
            'notifications': {
                'total': 250,
                'processed': 200,
                'sent': 180,
                'failed': 20,
                'pending': 50,
                'retried': 10,
                'success_rate_percent': 90.0,
                'retry_rate_percent': 5.0,
            },
        })
        self.assertEqual(last['resources']['m8-notificaciones-api']['cpu_avg_pct'], 42.5)
        self.assertIn('A - Base', summary)
        self.assertIn('D - Extremo', summary)
        self.assertIn('## Module Metrics', summary)
        self.assertIn('98.00% (441/450)', summary)
        self.assertIn('90.00% (180/200)', summary)
        self.assertIn('5.00% (10/200)', summary)
        self.assertIn('50 / 250', summary)
        self.assertIn('Container Resources (docker stats)', summary)

    def test_smoke_only_and_base_url_override(self):
        exit_code, http_calls, subprocess_calls, report, _ = self.run_campaign(
            ['--smoke-only', '--base-url', 'http://127.0.0.1:18088/'],
        )
        self.assertEqual(exit_code, 0)
        self.assertEqual(http_calls[0][:2], ('GET', 'http://127.0.0.1:18088/health'))
        k6_calls = [(cmd, env) for cmd, env in subprocess_calls if cmd[0] == '/usr/bin/k6']
        self.assertEqual(len(k6_calls), 1)
        self.assertEqual(k6_calls[0][1]['BASE_URL'], 'http://127.0.0.1:18088')
        self.assertEqual([run['phase'] for run in report['runs']], ['smoke'])

    def test_postgres_query_failure_falls_back_gracefully_without_failing_suite(self):
        exit_code, _, _, report, _ = self.run_campaign(['--smoke-only'], db_ok=False)
        self.assertEqual(exit_code, 0)
        self.assertEqual(report['status'], 'complete')
        self.assertIsNone(report['runs'][0]['module_metrics']['notifications'])
        self.assertEqual(report['runs'][0]['module_metrics']['qr_generation']['success_rate_percent'], 100.0)

    def test_unreachable_health_aborts_before_token_or_k6(self):
        exit_code, http_calls, subprocess_calls, report, _ = self.run_campaign(health_ok=False)
        self.assertEqual(exit_code, 1)
        self.assertEqual(len(http_calls), 1)
        self.assertEqual(subprocess_calls, [])
        self.assertEqual(report['status'], 'partial')
        self.assertIn('not reachable', report['error'])

    def test_rejected_keycloak_aborts_without_launching_k6(self):
        exit_code, _, subprocess_calls, report, _ = self.run_campaign(token_status=401)
        self.assertEqual(exit_code, 1)
        self.assertEqual(subprocess_calls, [])
        self.assertIn("Keycloak rejected client 'grupo-07' token request (HTTP 401).", report['error'])

    def test_failed_smoke_stops_before_load_levels(self):
        exit_code, _, subprocess_calls, report, _ = self.run_campaign(smoke_rate=0)
        self.assertEqual(exit_code, 1)
        k6_calls = [cmd for cmd, _ in subprocess_calls if cmd[0] == '/usr/bin/k6']
        self.assertEqual(len(k6_calls), 1)
        self.assertEqual(report['status'], 'partial')
        self.assertEqual([run['phase'] for run in report['runs']], ['smoke'])
        self.assertIn('Smoke did not complete', report['error'])

    def test_measure_supports_legacy_rate_qr_metric(self):
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary)
            (output / '50-vus.json').write_text(json.dumps({
                'metrics': {
                    'iterations': {'count': 100},
                    'qr_generation_success': {'passes': 95, 'fails': 5, 'value': 0.95},
                    'journey_completed': {'value': 0.95},
                    'notification_backlog': {'value': 0},
                    'plateau_requests': {'count': 400},
                    'plateau_errors': {'value': 0.05},
                    'plateau_latency': {'avg': 2.0, 'med': 1.5, 'p(90)': 3.0, 'p(95)': 4.0, 'p(99)': 5.0, 'max': 8.0},
                },
            }), encoding='utf-8')
            measured = run_suite.measure(output, '50-vus', 45)
            self.assertEqual(measured['module_metrics']['qr_generation'], {
                'total': 100,
                'succeeded': 95,
                'failed': 5,
                'success_rate_percent': 95.0,
            })

    def test_run_k6_pty_streams_ansi_to_stdout_and_strips_ansi_for_log(self):
        with tempfile.TemporaryDirectory() as temporary:
            tmp = Path(temporary)
            log_path = tmp / 'phase.log'
            stdout_buf = io.BytesIO()
            py_script = (
                'import sys; '
                'sys.stdout.write("\\x1b[32m✓ ok\\x1b[0m\\n\\x1b[31m✗ fail\\x1b[0m\\n"); '
                'sys.stdout.flush()'
            )
            code = run_suite._run_k6_pty(
                [sys.executable, '-c', py_script],
                {'PATH': '/usr/bin:/bin'},
                log_path,
                cwd=tmp,
                timeout=10,
                stdout_buffer=stdout_buf,
            )
            self.assertEqual(code, 0)
            raw_stdout = stdout_buf.getvalue().decode('utf-8')
            self.assertIn('\x1b[32m✓ ok\x1b[0m', raw_stdout)
            self.assertIn('\x1b[31m✗ fail\x1b[0m', raw_stdout)

            clean_log = log_path.read_text(encoding='utf-8')
            self.assertNotIn('\x1b', clean_log)
            self.assertIn('✓ ok\n', clean_log)
            self.assertIn('✗ fail\n', clean_log)

            code_nonzero = run_suite._run_k6_pty(
                [sys.executable, '-c', 'import sys; sys.exit(42)'],
                {'PATH': '/usr/bin:/bin'},
                tmp / 'fail.log',
                cwd=tmp,
                timeout=10,
                stdout_buffer=io.BytesIO(),
            )
            self.assertEqual(code_nonzero, 42)

            with self.assertRaises(subprocess.TimeoutExpired):
                run_suite._run_k6_pty(
                    [sys.executable, '-c', 'import time; time.sleep(5)'],
                    {'PATH': '/usr/bin:/bin'},
                    tmp / 'timeout.log',
                    cwd=tmp,
                    timeout=0.2,
                    stdout_buffer=io.BytesIO(),
                )


if __name__ == '__main__':
    unittest.main()
