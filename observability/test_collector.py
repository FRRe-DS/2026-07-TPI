import json
import os
import shlex
import subprocess
import unittest
from pathlib import Path

import collector


ROOT = Path(__file__).resolve().parent.parent
CLOUD = {
    'OTEL_SERVICE_NAME': 'm8-infra',
    'OTEL_EXPORTER_OTLP_PROTOCOL': 'http/protobuf',
    'OTEL_EXPORTER_OTLP_ENDPOINT': 'https://otlp.example.test/otlp',
    'OTEL_EXPORTER_OTLP_HEADERS': 'Authorization=Basic%20dummy%3D,x-test=a%2Cb+c',
}


class CollectorConfigTest(unittest.TestCase):
    def test_routes_all_signals_with_standard_headers(self):
        config = collector.build_config(CLOUD)
        exporter = config['exporters']['otlphttp']
        self.assertEqual(exporter['endpoint'], CLOUD['OTEL_EXPORTER_OTLP_ENDPOINT'])
        self.assertEqual(exporter['headers'], {'authorization': 'Basic dummy=', 'x-test': 'a,b+c'})
        for signal in ('traces', 'metrics', 'logs'):
            self.assertEqual(config['service']['pipelines'][signal]['receivers'], ['otlp'])
            self.assertEqual(config['service']['pipelines'][signal]['exporters'], ['otlphttp'])

    def test_selects_tls_grpc_when_requested(self):
        env = dict(CLOUD, OTEL_EXPORTER_OTLP_PROTOCOL='grpc',
                   OTEL_EXPORTER_OTLP_ENDPOINT='https://otlp.example.test:4317')
        config = collector.build_config(env)
        self.assertEqual(config['exporters']['otlp']['endpoint'], 'otlp.example.test:4317')
        self.assertEqual(config['service']['pipelines']['traces']['exporters'], ['otlp'])

    def test_bad_settings_fail_without_disclosing_credentials(self):
        for key, value in (
            ('OTEL_EXPORTER_OTLP_ENDPOINT', 'http://otlp.example.test/otlp'),
            ('OTEL_EXPORTER_OTLP_PROTOCOL', 'unsupported'),
            ('OTEL_EXPORTER_OTLP_HEADERS', 'private-dummy'),
            ('OTEL_EXPORTER_OTLP_HEADERS', 'authorization=private-dummy%0aX-Test'),
        ):
            with self.subTest(key=key, value=value), self.assertRaisesRegex(ValueError, f'^{key}:') as error:
                collector.build_config(dict(CLOUD, **{key: value}))
            self.assertNotIn('private-dummy', str(error.exception))


class ComposeTest(unittest.TestCase):
    def test_documented_collector_command_ignores_ambient_project_name(self):
        docs = (ROOT / 'observability/README.md').read_text(encoding='utf-8')
        command = next(shlex.split(line) for line in docs.splitlines()
                       if line.strip().startswith('docker compose') and 'observability/compose.yml' in line)
        result = subprocess.run(['docker', 'compose', '--env-file', '/dev/null',
                                 *command[2:command.index('up')], 'config', '--format', 'json'],
                                cwd=ROOT, env=dict(os.environ, **CLOUD, COMPOSE_PROJECT_NAME='m8-custom'),
                                capture_output=True, check=True, text=True)
        self.assertEqual(json.loads(result.stdout)['name'], 'm8-observability')

    def test_cloud_settings_belong_only_to_the_single_collector(self):
        env = dict(os.environ, **CLOUD, POSTGRES_DB='dummy', POSTGRES_USER='dummy',
                   POSTGRES_PASSWORD='dummy', RABBITMQ_USER='dummy', RABBITMQ_PASSWORD='dummy')

        env.pop('Observabilidad__Habilitada', None)
        env.pop('M8_OTLP_ENDPOINT', None)

        def services(*files):
            args = [arg for file in files for arg in ('-f', file)]
            result = subprocess.run(['docker', 'compose', '--env-file', '/dev/null', *args,
                                     'config', '--format', 'json'], cwd=ROOT, env=env,
                                    capture_output=True, check=True, text=True)
            return json.loads(result.stdout)['services']

        obs = services('observability/compose.yml')
        self.assertEqual(list(obs), ['collector'])
        self.assertTrue(CLOUD.items() <= obs['collector']['environment'].items())
        base = services('docker-compose.yml')['m8-api']
        self.assertEqual(base['environment']['Observabilidad__Habilitada'], 'false')
        self.assertNotEqual(base['environment']['OTEL_EXPORTER_OTLP_ENDPOINT'], CLOUD['OTEL_EXPORTER_OTLP_ENDPOINT'])
        api = services('docker-compose.yml', 'observability/app.compose.yml')['m8-api']
        self.assertEqual(api['environment']['Observabilidad__Habilitada'], 'true')
        self.assertEqual(api['environment']['OTEL_EXPORTER_OTLP_ENDPOINT'], 'http://collector:4317')
        self.assertNotIn('OTEL_EXPORTER_OTLP_HEADERS', api['environment'])
        self.assertEqual(set(api['networks']), {'default', 'observability'})
