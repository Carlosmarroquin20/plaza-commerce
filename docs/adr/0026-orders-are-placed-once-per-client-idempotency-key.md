# 0026 - Orders are placed once per client idempotency key

**Status:** Accepted
**Date:** 2026-12-12

## Context

Every step of the checkout after the order is accepted is idempotent: consumers deduplicate
messages (ADR 0005) and the payment provider admits one charge per key (ADR 0010). The step
before it was not. `placeOrder` created a new order on every call, so a client that did not get
an answer had no safe move:

- The gateway calls Orders with a timeout and does not retry writes (ADR 0022). When the
  connection drops after Orders committed, the client gets `SERVICE_UNAVAILABLE` for an order
  that exists and will be charged.
- Retrying placed a second order and charged it as well. The error message could only ask the
  customer to check their orders first, which a mobile client on a bad network cannot do
  reliably, and which is a race anyway: the first order may not be listed yet.

Both the README and ADR 0024 listed this as a known limit.

## Decision

`placeOrder` takes an idempotency key chosen by the client, and the same customer sending the
same key again gets the order that key placed, never a second one.

- **Required.** `PlaceOrderInput.idempotencyKey: String!`, 1 to 64 letters, digits, `-` or `_`
  (a new UUID per order is the expected choice). An optional key would be forgotten by exactly
  the clients that need it. The gateway sends it to Orders in an `Idempotency-Key` header, the
  convention Payments already uses with the provider; both the gateway and Orders validate it,
  so a key that is not a valid header value is refused as a bad key.
- **Scoped to the customer.** The key is stored on the order with a unique index on
  `(customer_id, idempotency_key)`. The same key from two customers is two orders, and nobody
  can read somebody else's order by guessing their key.
- **The same key must mean the same order.** Orders stores a SHA-256 hash of the payment token
  and the merged lines in product order. A key sent again with a different request is refused
  with `422`, and nothing is stored: answering with the first order would hide a client bug, and
  placing a second one would make the key meaningless. Only the hash is kept, so the request
  hash adds no second copy of the payment token.
- **Looked up before anything else is called.** A known key is answered before Catalog is asked
  for prices, so a retry works while Catalog is down.
- **The database settles races.** Two requests with the same key that both miss the lookup
  both try to insert; the unique index rejects the second, whose transaction (the order and
  its `OrderPlaced` message, ADR 0004) is rolled back. That request then reads the winner and
  answers with it. No lock is taken on the happy path.
- **The answer to a retry is the order as it is now**, with the same `202` and an
  `Idempotent-Replayed: true` header, not a stored copy of the first response. The order may
  have moved on to `Confirmed`, which is what a client that is retrying wants to know.

## Consequences

- A client that does not know whether its order went through sends it again with the same key.
  The `SERVICE_UNAVAILABLE` message for `placeOrder` now says so instead of "check your orders".
- Measured end to end: an order whose response was lost and that was sent again is one order
  with one charge; ten concurrent requests with one key make one order and one `OrderPlaced`
  message; a key reused for another order is refused and stores nothing. With the duplicate-key
  handling disabled, nine of the ten concurrent requests fail; with a new key per attempt, the
  lost-response test finds two orders.
- Breaking change to the public API: `idempotencyKey` is required. There are no external
  clients yet; the kind purchase flow and the load test send one.
- One indexed lookup is added before each new order. It was not measured separately; the load
  test has not been rerun for this change.
- Keys live as long as their orders and are never expired. A client that reuses keys for
  different orders gets `422`, by design. Orders placed before this change have no key, and
  PostgreSQL allows any number of `NULL`s in the unique index.
- The gateway still does not retry `placeOrder` itself. It now could, since the request is safe
  to repeat, but the retry policy is per client and method (ADR 0022) and the client's own retry
  already covers the case.

## Alternatives considered

- **A separate idempotency table that stores the response and expires (the Stripe model).** More
  general, since any endpoint could use it, but it needs a second table, a purge job and a
  stored response that goes stale. Only one endpoint needs it today, and the order row is
  already the record of what the key did.
- **Deduplicating by content** (same customer and same lines within a few minutes). Needs no
  client change, but it refuses a real second purchase of the same thing and depends on a
  window picked by hand.
- **An optional key.** Backwards compatible, but the clients that omit it keep the original
  problem, and nothing tells them they have it.
- **Keys unique across all customers.** Simpler index, but one customer could learn whether a
  key was used by another, and a collision between two clients would refuse an honest order.
