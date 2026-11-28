import { check, sleep } from 'k6';
import http from 'k6/http';

export const options = { discardResponseBodies: true };

const baseUrl = (__ENV.BASE_URL || 'http://localhost:8088').replace(/\/+$/, '');
const body = JSON.stringify({
  clienteId: '00000000-0000-4000-8000-000000000001',
  validezSegundos: 30,
});

export default function () {
  const tripId = crypto.randomUUID();
  const response = http.post(`${baseUrl}/api/v1/viajes/${tripId}/qr`, body, {
    headers: { 'Content-Type': 'application/json' },
    redirects: 0,
    tags: { name: 'POST /api/v1/viajes/{viajeId}/qr' },
  });
  check(response, { 'QR created (201)': (r) => r.status === 201 });
  sleep(1);
}
