// Order API through its public entry point (APIM, or a service directly).
//   k6 run -e BASE_URL=https://<apim>/orders -e TOKEN=<access token> -e PROFILE=load tests/performance/orders-api.js
// The token needs the orders.read and orders.write scopes plus an Operator or Administrator role. It must outlive the run (soak runs are
// long: use a client-credentials token from a test app, not a user token).
// Test data: every created order belongs to a customer id starting with PERF-, so it is easy to find and clean up afterwards.
import http from 'k6/http';
import { check, group, sleep } from 'k6';
import { Rate, Trend } from 'k6/metrics';
import { profile } from './profiles.js';

const base = __ENV.BASE_URL;
const token = __ENV.TOKEN;
if (!base || !token) {
  throw new Error('Set BASE_URL (for example https://apim.example/orders) and TOKEN.');
}

const writeFailures = new Rate('order_write_failures');
const createDuration = new Trend('order_create_duration', true);

export const options = {
  ...profile(),
  // Targets (docs/performance.md): reads p95 < 500 ms, writes p95 < 800 ms, fewer than 1% failures.
  thresholds: {
    'http_req_failed': ['rate<0.01'],
    'http_req_duration{kind:read}': ['p(95)<500'],
    'http_req_duration{kind:write}': ['p(95)<800'],
    'order_write_failures': ['rate<0.01'],
  },
};

const headers = (extra = {}) => ({
  Authorization: `Bearer ${token}`,
  'Content-Type': 'application/json',
  ...extra,
});

export default function () {
  const customerId = `PERF-${__VU % 50}`; // 50 customers: enough spread across Cosmos partitions, few enough to see hot-partition effects
  const correlation = `perf-${__VU}-${__ITER}`;

  group('create then read back', () => {
    const created = http.post(base, JSON.stringify({ customerId, amount: 10 + (__ITER % 90) }), {
      headers: headers({ 'X-Correlation-Id': correlation }),
      tags: { kind: 'write' },
    });
    const ok = check(created, { 'created (201)': (r) => r.status === 201, 'correlation echoed': (r) => r.headers['X-Correlation-Id'] === correlation });
    writeFailures.add(!ok);
    createDuration.add(created.timings.duration);
    if (!ok) {
      return;
    }

    const order = created.json();
    const read = http.get(`${base}/${order.id}?customerId=${customerId}`, { headers: headers(), tags: { kind: 'read' } });
    check(read, { 'read back (200)': (r) => r.status === 200 });
  });

  group('list', () => {
    const list = http.get(`${base}?customerId=${customerId}`, { headers: headers(), tags: { kind: 'read' } });
    check(list, { 'list (200)': (r) => r.status === 200 });
  });

  sleep(1); // think time: a user, not a loop
}
