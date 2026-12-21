import http from 'k6/http';
import { check } from 'k6';

const baseUrl = (__ENV.BASE_URL || 'http://localhost').replace(/\/+$/, '');

// Start the test: k6 run -e TARGET_RPS=300 tests/testcase_1.js
const targetRps = Number(__ENV.TARGET_RPS || 300);
if (!Number.isInteger(targetRps) || targetRps <= 0) {
    throw new Error('TARGET_RPS must be a positive integer');
}

const startRate = Math.min(100, targetRps);
const stepDuration = '30s';
const stages = [{ duration: stepDuration, target: startRate }];
for (let rate = 100; rate < targetRps; rate += 100) {
    const target = Math.min(rate + 100, targetRps);
    stages.push({ duration: '0s', target }, { duration: stepDuration, target });
}
stages.push({ duration: '30m', target: targetRps });

export const options = {
    scenarios: {
        stepped_rps: {
            executor: 'ramping-arrival-rate',
            startRate,
            timeUnit: '1s',
            stages,
            preAllocatedVUs: Math.min(200, targetRps),
            maxVUs: targetRps,
        },
    },
    thresholds: {
        http_req_failed: ['rate<0.01'],
    },
};

export default function () {
    const payload = JSON.stringify({
        goodsName: `Item-${__VU}-${__ITER}`,
        price: 10.00,
    });

    const res = http.post(`${baseUrl}/orders/api/orders`, payload, {
        headers: { 'Content-Type': 'application/json' },
    });

    check(res, {
        'status is 201': (r) => r.status === 201,
    });
}
