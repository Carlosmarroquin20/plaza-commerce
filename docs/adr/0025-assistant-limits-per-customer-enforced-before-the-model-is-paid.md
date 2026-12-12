# 0025 - Assistant limits are counted per customer and enforced before the model is paid

**Status:** Accepted
**Date:** 2026-12-12

## Context

A review of the README's security claims against the code found three ways around the
assistant's spending limits (ADR 0014):

- **One rate limit for the whole store.** The assistant limited messages per client address.
  Behind the gateway every message comes from the gateway's address, so all customers shared
  one allowance of 30 messages a minute. One customer could use it up and lock everybody else
  out, and the gateway reported the refusal as "this conversation has reached its limit", which
  sent customers to start new conversations that were refused too.
- **Twenty messages in one request.** `askAssistant` costs 50 against a query cost limit of
  1000, so one GraphQL request could carry twenty of them under aliases, past the gateway's
  per-request rate limit.
- **Turns that were paid for but not counted.** The model was called before the turn was saved.
  Several messages sent at once to one conversation all called the model; the first to save
  won and the others were refused with 409, after their calls had been made and their cost
  left unrecorded. The README's "at most one turn over the limit" did not hold. A client that
  disconnected also cancelled the call, after the provider may already have charged for it.

## Decision

**The rate limit counts customers.** The gateway sends the customer, the token's subject, in an
`X-Plaza-Customer` header, and the assistant partitions its limit by it. A caller that sends no
header (a test, a tool inside the cluster) is counted by its address, as before.

**A 429 says why.** The problem details carry a `reason`: `rate_limited`, with `Retry-After`, or
`conversation_budget_exhausted`. The gateway tells the customer to wait in the first case and
to start a new conversation only in the second; when the reason is missing it says to wait,
because a new conversation does not help a customer who is sending too fast.

**One assistant message per GraphQL request.** The resolver records in the request's context
that a message was sent; a second `askAssistant` in the same request is answered with an
error and does not reach the assistant.

**A turn claims its conversation before the model is called.** The conversation gets a
`turn_started_at` column. A turn sets it and saves before calling the model, under the
optimistic concurrency check (`xmin`) the conversation already had. Another message on the same
conversation either finds the claim or loses the race to save it, and gets 409 in both cases,
before anything is spent. The claim is cleared when the turn is saved, released when the model
fails, and stops counting after two minutes if the process dies in between.

**A turn is not cancelled by the client.** The model call and the final save run to the end even
if the client goes away, so the cost of every call that was made is recorded.

## Consequences

- Each customer has the full allowance (30 messages a minute by default) whatever the others
  do. `AssistantBehaviourTests.Each_customer_behind_the_gateway_has_its_own_share_of_requests`
  shows it: a customer who uses up their share is refused and a second customer from the same
  address is not.
- Eight messages sent at once to one conversation make one model call, which is recorded; the
  other seven get 409 without reaching the model
  (`AssistantBehaviourTests.Messages_sent_at_once_to_one_conversation_call_the_model_once...`).
  "At most one turn over the limit" holds again.
- The header is trusted, like everything else on the internal APIs (ADR 0018): a caller inside
  the cluster can say it is any customer. Network policies keep the assistant reachable only
  from the gateway (ADR 0024).
- A conversation answers one message at a time. A client that sends a second message before the
  first is answered gets 409 and must send it again.
- If the process stops in the middle of a turn, the conversation is busy for two minutes and
  the cost of that turn is not recorded.
- A customer who closes the connection still has the turn counted against the conversation.

## Alternatives considered

- **Limiting assistant messages in the gateway instead.** The gateway knows the customer
  without a header. But the money is spent in the assistant, which would still have one
  allowance per address for every other caller, and the limit would be configured in two
  places.
- **Reserving the worst-case cost of a turn before the call.** Bounds the overshoot without
  making turns wait for each other. The worst case (4096 output tokens times 6 tool rounds) is
  larger than the whole default budget of a conversation, so the reservation would close
  conversations long before they had spent their limit.
- **Locking the conversation row for the whole turn** (`SELECT ... FOR UPDATE`). Serialises
  turns just as well, but holds a transaction and a connection open for the seconds a model
  call takes, against a pool of 15 connections per service.
- **Raising the GraphQL cost of `askAssistant` to the cost limit.** Also allows one per
  request, but only for as long as the weights stay as they are, and cost weights are
  judgments (ADR 0019). A rule says what is meant.
