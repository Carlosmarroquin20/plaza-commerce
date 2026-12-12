# 0024 - Kubernetes manifests with Kustomize, deployed and exercised in kind on every change

**Status:** Accepted
**Date:** 2026-12-10

## Context

Aspire runs Plaza on a developer machine (ADR 0002). It says nothing about how the system
runs as separate workloads on a cluster: how services find each other, where secrets come
from, what happens when they start before their database, and whether the internal APIs,
which trust their callers (ADR 0018), can be reached by anyone else. Those are the questions a
deployment answers, and they are only answered by deploying.

## Decision

**Plain manifests, composed with Kustomize** (`deploy/k8s`).

- `base`: the namespace, PostgreSQL and Redpanda as StatefulSets with pinned images, a
  Deployment and a Service per Plaza service, and the network policies. What every Plaza
  service has in common (probes, resources, security context, configuration) is one patch
  applied to all of them, so each service manifest says only what is its own.
- `overlays/kind`: a test environment. The demo catalogue is loaded and the gateway is
  published on a node port.
- Images are short names in the manifests; the deploy step says where they come from, a
  local tag or a registry digest (ADR 0023).

**Secrets are created at deploy time and exist only in the cluster.** `deploy/kind/deploy.sh`
generates a random password per database role, the gateway's signing key and, on `main`, the
registry credentials, and passes them to `kubectl` through stdin. No secret is in the
repository or on a command line.

**Least privilege, enforced by the cluster.**
- One PostgreSQL role per service, owning only its database.
- The namespace enforces the Pod Security "restricted" profile: no pod may run as root,
  escalate privileges or keep Linux capabilities. Service containers also have a read-only
  root file system and no service account token.
- Network policies deny all incoming connections, then allow each one that the design needs:
  anyone to the gateway; the gateway to Orders and the assistant; Orders, the assistant, the
  MCP server and the gateway to Catalog; and so on, down to PostgreSQL and Redpanda, which
  only the services that use them can reach. The MCP server is reachable by nobody outside
  until it has authentication (ADR 0016).

**Services wait for their dependencies instead of crashing.** A service applies its
migrations before it serves, waiting up to five minutes for its database, and the startup
probe allows the same. Readiness is the service's own health check, which includes its
database.

**Deployed and exercised on every pull request and on main** (`.github/workflows/deploy.yml`):
a one-node kind cluster is created on the runner, Plaza is deployed and waited for, and then:

1. `deploy/kind/network-check.sh` starts a pod with no Plaza role inside the namespace and
   another outside it, and checks that only the gateway answers them. Every other service,
   the database and the broker must time out, with the gateway answering from the same pod
   as the control.
2. `deploy/kind/purchase-flow.js` (k6) does a purchase through the public API only: search, place
   an order with a token, follow it to Confirmed over Kafka, find it in "my orders", get a cart
   from the assistant, and check that orders need a token and that introspection and the
   development token endpoint are off.

## What deploying found

Three problems that no test running services in one process could show:

- **Services crashed until PostgreSQL was up.** They ran their migrations at start-up and
  died on the first refused connection; on a fresh node every service restarted several times
  before settling. Now they wait.
- **Waiting is not enough if the probe does not wait too.** With the image still being pulled,
  PostgreSQL took more than two minutes and the startup probe killed the waiting services. The
  probe and the wait now share a five-minute budget.
- **The first request to a fresh service is slow.** Compilation and new connections made the
  first `placeOrder` and the first call to the assistant take more than 3 s, the attempt
  timeout of ADR 0022, so they failed as "Unexpected Execution Error". Internal calls now allow
  10 s per attempt (30 s for the assistant), and the gateway reports an unreachable service as
  `SERVICE_UNAVAILABLE`, telling the customer to check their orders before retrying a
  `placeOrder` that may have gone through.

## Consequences

- A change that breaks the deployment, the network boundary or the purchase flow fails the pull
  request, on a cluster built from the same manifests a real environment would use.
- The internal APIs' trust in their callers is now backed by the network, in this deployment.
  Without network policies (a cluster whose network plugin ignores them) it is not.
- kind is one node with local storage: no node failures, no rolling upgrades under load, no
  ingress controller or TLS. Those belong to a real cluster.
- PostgreSQL and Redpanda run as single instances with no backups. A production environment
  would use managed or operator-run, replicated versions; these manifests are for testing.
- The signing key of the gateway is a shared secret. A real environment sets `Auth__Authority`
  to an identity provider instead (ADR 0018).
- `placeOrder` is not idempotent. A client that retries after `SERVICE_UNAVAILABLE` may place
  the order twice; an idempotency key on orders would close that. (Closed by ADR 0026: `placeOrder` takes a
  client idempotency key, and a retry with the same key returns the same order.)

## Alternatives considered

- **Helm.** Templates and packaging for others to install. Plaza has one consumer, and
  templates make it harder to read what is actually deployed; Kustomize overlays stay plain
  YAML.
- **Generating manifests from the Aspire model (`aspire publish`, Aspirate).** One source of
  truth for local and deployed topology. The output still needs the hardening, the policies and
  the secrets added by hand, and the generator is a moving part to keep up with.
- **Docker Compose in CI instead of Kubernetes.** Simpler and faster, and it tests none of what
  this phase is about: probes, policies, pod security, service discovery by DNS.
- **A shared, long-lived test cluster.** Faster per run and closer to production, and it costs
  money, needs credentials in CI and collects state between runs. kind gives every run a new,
  empty cluster for free.
- **One PostgreSQL superuser for all services.** Simpler secrets, and any service could read or
  drop every other service's data.
- **Running migrations as a Kubernetes Job before the services.** The usual pattern with many
  replicas, since only one process should migrate. With one replica per service, migrating at
  start-up is simpler; it becomes a Job when replicas grow.
