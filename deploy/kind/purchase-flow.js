// The purchase flow against a deployed Plaza, through the public gateway only: find a product,
// buy it, follow the order to Confirmed, see it among my orders, ask the assistant for a cart.
// Run with k6; it fails (non-zero exit) if any check fails.
//
//   GATEWAY_URL  the gateway, e.g. http://localhost:8080
//   SIGNING_KEY  the gateway's token signing key (base64), read from the cluster's secret

import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import crypto from 'k6/crypto';
import encoding from 'k6/encoding';
import { Counter } from 'k6/metrics';

const GATEWAY = __ENV.GATEWAY_URL || 'http://localhost:8080';
const completed = new Counter('flow_completed');

export const options = {
  vus: 1,
  iterations: 1,
  // Every check passes, and the flow reached its end: an exception in the middle would
  // otherwise only end the iteration, and k6 would still exit with success.
  thresholds: { checks: ['rate==1'], flow_completed: ['count==1'] },
};

// A token for a new customer, signed like the gateway expects (ADR 0018). In a real
// environment an identity provider issues it.
function tokenFor(customerId) {
  const now = Math.floor(Date.now() / 1000);
  const header = encoding.b64encode(JSON.stringify({ alg: 'HS256', typ: 'JWT' }), 'rawurl');
  const payload = encoding.b64encode(JSON.stringify({
    sub: customerId, iss: 'plaza-local', aud: 'plaza-api', iat: now, nbf: now, exp: now + 600,
  }), 'rawurl');
  const key = encoding.b64decode(__ENV.SIGNING_KEY, 'std');
  const signature = crypto.hmac('sha256', key, `${header}.${payload}`, 'base64rawurl');
  return `${header}.${payload}.${signature}`;
}

// A random version 4 GUID: each run is a new customer.
function newGuid() {
  const bytes = new Uint8Array(crypto.randomBytes(16));
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

function graphql(query, variables, token) {
  const headers = { 'Content-Type': 'application/json' };
  if (token) {
    headers.Authorization = `Bearer ${token}`;
  }
  const response = http.post(`${GATEWAY}/graphql`, JSON.stringify({ query, variables }), { headers });
  if (response.status !== 200) {
    fail(`gateway answered ${response.status}: ${response.body}`);
  }
  return response.json();
}

// A call that must succeed: its errors, if any, end the flow with the reason.
function query(text, variables, token) {
  const body = graphql(text, variables, token);
  if (body.errors) {
    fail(`GraphQL errors: ${JSON.stringify(body.errors)}`);
  }
  return body.data;
}

export default function () {
  if (!__ENV.SIGNING_KEY) {
    fail('SIGNING_KEY is not set');
  }
  const token = tokenFor(newGuid());

  // 1. The catalogue is public, with stock.
  const search = query('{ searchProducts(query: "standing desk", first: 1) { id name priceCents availableStock } }');
  const desk = search.searchProducts[0];
  check(desk, {
    'search finds the standing desk': (d) => d && d.name === 'Standing Desk 120 cm',
    'the desk is in stock': (d) => d && d.availableStock > 0,
  });

  // 2. Buy it, with a key of our own for this order.
  const placeOrder = 'mutation($input: PlaceOrderInput!) { placeOrder(input: $input) { order { id status totalCents } errors } }';
  const input = { idempotencyKey: newGuid(), paymentToken: 'tok_test_visa', lines: [{ productId: desk.id, quantity: 1 }] };
  const placed = query(placeOrder, { input }, token);
  const order = placed.placeOrder.order;
  check(placed.placeOrder, {
    'the order is accepted': (p) => p.order !== null && p.errors.length === 0,
    'the order is priced by the catalogue': (p) => p.order !== null && p.order.totalCents === desk.priceCents,
  });
  if (!order) {
    fail(`order refused: ${JSON.stringify(placed.placeOrder.errors)}`);
  }

  // A client that never got the answer sends the order again with the same key (ADR 0026).
  const again = query(placeOrder, { input }, token).placeOrder;
  check(again, { 'sending the order again returns the same order': (p) => p.order !== null && p.order.id === order.id });

  // 3. Follow it through stock reservation and payment, over Kafka, to Confirmed.
  let status = order.status;
  const deadline = Date.now() + 60000;
  while (!['Confirmed', 'Rejected', 'PaymentFailed', 'Expired'].includes(status) && Date.now() < deadline) {
    sleep(0.5);
    status = query('query($id: UUID!) { order(id: $id) { status } }', { id: order.id }, token).order.status;
  }
  check(status, { 'the order is confirmed': (s) => s === 'Confirmed' });

  // 4. It is mine, with its product.
  const mine = query('{ myOrders { id status items { quantity product { name } } } }', null, token).myOrders;
  check(mine, {
    'my orders list the order': (m) => m.length === 1 && m[0].id === order.id,
    'the order line has its product': (m) => m.length === 1 && m[0].items[0].product.name === 'Standing Desk 120 cm',
  });

  // 5. The assistant builds a cart from a need.
  const assistant = query(
    'mutation($id: UUID!) { askAssistant(conversationId: $id, text: "I need a desk lamp") { reply cart { totalCents } error } }',
    { id: '0f3c1d4e-8a2b-4c6d-9e1f-a2b3c4d5e6f7' }, token).askAssistant;
  check(assistant, { 'the assistant builds a cart': (a) => a.cart !== null && a.cart.totalCents === 3200 });

  // 6. What must stay closed.
  const anonymous = graphql('{ myOrders { id } }');
  check(anonymous, {
    'orders need a token': (r) => r.errors && r.errors[0].extensions.code === 'AUTH_NOT_AUTHENTICATED',
  });
  const introspection = http.post(`${GATEWAY}/graphql`, JSON.stringify({ query: '{ __schema { queryType { name } } }' }),
    { headers: { 'Content-Type': 'application/json' } });
  check(introspection, {
    'introspection is off in production': (r) => r.status === 400 && r.json('errors.0.extensions.code') === 'HC0046',
  });
  const devToken = http.post(`${GATEWAY}/dev/token`);
  check(devToken, { 'there is no development token endpoint': (r) => r.status === 404 });

  completed.add(1);
}
