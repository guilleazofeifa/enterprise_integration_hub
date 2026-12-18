// The ERP mock on its own: the baseline for what the Integration Service can expect from its dependency, and a way to check
// the load generator itself before blaming a service. No authentication.
//   k6 run -e BASE_URL=http://localhost:5049 -e PROFILE=load tests/performance/erp-mock.js
import http from 'k6/http';
import { check, sleep } from 'k6';
import { profile } from './profiles.js';

const base = __ENV.BASE_URL || 'http://localhost:5049';

export const options = {
  ...profile(),
  thresholds: {
    http_req_failed: ['rate<0.01'],
    'http_req_duration{kind:write}': ['p(95)<200'],
    'http_req_duration{kind:read}': ['p(95)<100'],
  },
};

export default function () {
  const id = `PERF-${__VU}-${__ITER}`;
  const body = JSON.stringify({ customerId: `PERF-${__VU % 50}`, status: 'Pending', amount: 25.5, occurredAt: new Date().toISOString() });
  const params = { headers: { 'Content-Type': 'application/json', 'X-Correlation-Id': id } };

  const put = http.put(`${base}/erp/orders/${id}`, body, { ...params, tags: { kind: 'write' } });
  check(put, { 'upserted (201)': (r) => r.status === 201 });

  // Same id again: the ERP must treat it as an update, never a duplicate (idempotent upsert).
  const again = http.put(`${base}/erp/orders/${id}`, body, { ...params, tags: { kind: 'write' } });
  check(again, { 'idempotent (200)': (r) => r.status === 200 });

  const get = http.get(`${base}/erp/orders/${id}`, { tags: { kind: 'read' } });
  check(get, { 'read back (200)': (r) => r.status === 200 });

  sleep(0.1);
}
