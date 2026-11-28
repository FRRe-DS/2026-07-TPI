import { check, sleep } from 'k6';
import exec from 'k6/execution';
import http from 'k6/http';
import { inPlateau, recordPlateau, requestOptions } from './performance.js';

export { options } from './performance.js';

const performanceRequestOptions = requestOptions(202);

const baseUrl = (__ENV.BASE_URL || 'http://localhost:8088').replace(/\/+$/, '');
const { ACCESS_TOKEN, RECIPIENT_ID, RETRY_RECIPIENT_ID } = __ENV;

if (!ACCESS_TOKEN || !RECIPIENT_ID) {
  throw new Error('Set ACCESS_TOKEN and RECIPIENT_ID before running this test.');
}

export default function () {
  const useRetryRecipient = RETRY_RECIPIENT_ID && (exec.scenario.iterationInTest + 1) % 10 === 0;
  const body = JSON.stringify({
    destinatarioId: useRetryRecipient ? RETRY_RECIPIENT_ID : RECIPIENT_ID,
    rol: 'CLIENTE',
    canal: 'EMAIL',
    asunto: 'k6 notification test',
    mensaje: 'Test message for the local mail sink.',
  });
  const startedInPlateau = inPlateau();
  const response = http.post(`${baseUrl}/api/v1/notificaciones`, body, {
    headers: {
      'Content-Type': 'application/json',
      Authorization: `Bearer ${ACCESS_TOKEN}`,
      'Idempotency-Key': crypto.randomUUID(),
    },
    ...performanceRequestOptions,
    redirects: 0,
  });
  recordPlateau(response, 202, startedInPlateau);
  check(response, { 'Notification intake accepted (202)': (r) => r.status === 202 });
  sleep(1);
}
