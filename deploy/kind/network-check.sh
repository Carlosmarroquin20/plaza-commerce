#!/usr/bin/env bash
# Checks from inside the cluster that the network policies do what ADR 0024 says: only the
# gateway answers strangers, and the internal services, the database and the broker do not.
#
# A "stranger" is a pod with no Plaza role: one inside the plaza namespace and one outside it.
# Each blocked connection is paired with a working one from the same pod, so a timeout means
# "refused by policy", not "the probe has no network".
set -uo pipefail

KUBECTL=${KUBECTL:-kubectl}
failures=0

probe_pod() {
  local namespace=$1
  $KUBECTL -n "$namespace" apply -f - <<YAML > /dev/null
apiVersion: v1
kind: Pod
metadata:
  name: network-probe
  labels:
    app.kubernetes.io/name: network-probe
spec:
  automountServiceAccountToken: false
  securityContext:
    runAsNonRoot: true
    runAsUser: 100
    runAsGroup: 101
    seccompProfile:
      type: RuntimeDefault
  containers:
    - name: curl
      image: curlimages/curl:8.17.0@sha256:935d9100e9ba842cdb060de42472c7ca90cfe9a7c96e4dacb55e79e560b3ff40
      command: ["sleep", "3600"]
      securityContext:
        allowPrivilegeEscalation: false
        readOnlyRootFilesystem: true
        capabilities:
          drop: ["ALL"]
YAML
  $KUBECTL -n "$namespace" wait --for=condition=Ready pod/network-probe --timeout=2m > /dev/null
}

# expect <namespace> <url> open|blocked
expect() {
  local namespace=$1 url=$2 wanted=$3 code
  code=$($KUBECTL -n "$namespace" exec network-probe -- curl -s -o /dev/null -w '%{http_code}' --connect-timeout 3 --max-time 5 "$url" 2> /dev/null)
  local status=$?
  local got
  if [ "$status" -eq 0 ] || [ "$status" -eq 52 ]; then
    got=open      # an HTTP answer, or a connection the server closed (PostgreSQL, Kafka)
  else
    got=blocked   # no connection within the timeout
  fi
  if [ "$got" = "$wanted" ]; then
    printf '  ok    %-10s -> %-55s %s\n' "$namespace" "$url" "$got"
  else
    printf '  FAIL  %-10s -> %-55s expected %s, got %s (curl %s, http %s)\n' "$namespace" "$url" "$wanted" "$got" "$status" "$code"
    failures=$((failures + 1))
  fi
}

$KUBECTL create namespace plaza-outside --dry-run=client -o yaml | $KUBECTL apply -f - > /dev/null
probe_pod plaza
probe_pod plaza-outside

echo "From a pod without a Plaza role inside the namespace:"
expect plaza http://gateway/health/live open
expect plaza http://catalog/health/live blocked
expect plaza http://inventory/health/live blocked
expect plaza http://orders/health/live blocked
expect plaza http://payments/health/live blocked
expect plaza http://payment-provider/health/live blocked
expect plaza http://assistant/health/live blocked
expect plaza http://mcp/health/live blocked
expect plaza telnet://postgres:5432 blocked
expect plaza telnet://redpanda:9092 blocked

echo "From a pod in another namespace:"
expect plaza-outside http://gateway.plaza/health/live open
expect plaza-outside http://orders.plaza/health/live blocked
expect plaza-outside telnet://postgres.plaza:5432 blocked

$KUBECTL -n plaza delete pod network-probe --wait=false > /dev/null
$KUBECTL delete namespace plaza-outside --wait=false > /dev/null

if [ "$failures" -ne 0 ]; then
  echo "$failures network check(s) failed"
  exit 1
fi
echo "Network policies hold."
