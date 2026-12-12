#!/usr/bin/env bash
# Deploys Plaza into the current Kubernetes cluster (a kind cluster in CI) and waits until
# every workload is ready.
#
#   deploy/kind/deploy.sh <image-map>
#
# The image map has one line per image: "plaza-catalog=<reference>", where the reference is
# a tag (plaza-catalog:local, loaded into kind) or a digest (ghcr.io/...@sha256:...).
#
# KUBECTL and KUSTOMIZE override the commands used, e.g. to run kubectl inside the kind node.
set -euo pipefail

root=$(cd "$(dirname "$0")/../.." && pwd)
images=${1:?usage: deploy.sh <image-map>}
KUBECTL=${KUBECTL:-kubectl}
KUSTOMIZE=${KUSTOMIZE:-kubectl kustomize}
ns=plaza

dump_state() {
  echo "::group::Cluster state after a failed deployment"
  $KUBECTL -n "$ns" get pods -o wide || true
  $KUBECTL -n "$ns" get events --sort-by=.lastTimestamp | tail -n 40 || true
  for pod in $($KUBECTL -n "$ns" get pods -o name 2>/dev/null); do
    echo "--- $pod"
    $KUBECTL -n "$ns" logs "$pod" --all-containers --tail=40 || true
  done
  echo "::endgroup::"
}
trap 'dump_state' ERR

# The namespace first, so the secrets below have somewhere to go.
$KUBECTL apply -f - < "$root/deploy/k8s/base/namespace.yaml"

secret_exists() { $KUBECTL -n "$ns" get secret "$1" > /dev/null 2>&1; }
random() { openssl rand -hex 24; }

# Secrets are generated here, at deploy time, and exist only in the cluster: nothing secret is
# in the repository. Values go through stdin, never on a command line.
if ! secret_exists plaza-postgres; then
  roles=""
  connections=""
  for service in catalog inventory orders payments payment-provider notifications assistant; do
    database=${service//-/_}
    password=$(random)
    roles+="$database=$password"$'\n'
    connections+="$service=Host=postgres;Database=$database;Username=$database;Password=$password"$'\n'
  done
  printf 'superuser-password=%s\n' "$(random)" | $KUBECTL -n "$ns" create secret generic plaza-postgres --from-env-file=/dev/stdin
  printf '%s' "$roles" | $KUBECTL -n "$ns" create secret generic plaza-postgres-roles --from-env-file=/dev/stdin
  printf '%s' "$connections" | $KUBECTL -n "$ns" create secret generic plaza-database --from-env-file=/dev/stdin
fi
if ! secret_exists plaza-gateway; then
  printf 'signing-key=%s\n' "$(openssl rand -base64 32)" | $KUBECTL -n "$ns" create secret generic plaza-gateway --from-env-file=/dev/stdin
fi

# Images from a registry that needs credentials: the cluster pulls with a token given here.
if [ -n "${IMAGE_PULL_TOKEN:-}" ]; then
  auth=$(printf '%s:%s' "${IMAGE_PULL_USER:?IMAGE_PULL_USER}" "$IMAGE_PULL_TOKEN" | base64 | tr -d '\n')
  printf '{"auths":{"%s":{"auth":"%s"}}}' "${IMAGE_REGISTRY:-ghcr.io}" "$auth" |
    $KUBECTL -n "$ns" create secret generic registry-credentials --type=kubernetes.io/dockerconfigjson \
      --from-file=.dockerconfigjson=/dev/stdin --dry-run=client -o yaml | $KUBECTL apply -f - > /dev/null
  # The namespace's default service account is created a moment after the namespace.
  until $KUBECTL -n "$ns" get serviceaccount default > /dev/null 2>&1; do sleep 1; done
  $KUBECTL -n "$ns" patch serviceaccount default \
    -p '{"imagePullSecrets":[{"name":"registry-credentials"}]}' > /dev/null
fi

# A kustomization on top of the kind overlay that says which image each service runs.
generated="$root/deploy/.generated/kind"
rm -rf "$generated"
mkdir -p "$generated"
{
  echo "apiVersion: kustomize.config.k8s.io/v1beta1"
  echo "kind: Kustomization"
  echo "resources:"
  echo "  - ../../k8s/overlays/kind"
  echo "images:"
  while IFS='=' read -r name reference; do
    [ -z "$name" ] && continue
    echo "  - name: $name"
    if [[ $reference == *@sha256:* ]]; then
      echo "    newName: ${reference%@*}"
      echo "    digest: ${reference#*@}"
    else
      echo "    newName: ${reference%:*}"
      echo "    newTag: ${reference##*:}"
    fi
  done < "$images"
} > "$generated/kustomization.yaml"

# Git Bash on Windows: a Windows kubectl needs a Windows path.
render_path=$generated
if command -v cygpath > /dev/null; then
  render_path=$(cygpath -m "$generated")
fi
$KUSTOMIZE "$render_path" | $KUBECTL apply -f -

$KUBECTL -n "$ns" rollout status statefulset/postgres --timeout=5m
$KUBECTL -n "$ns" rollout status statefulset/redpanda --timeout=5m
for deployment in catalog inventory payment-provider orders payments notifications assistant mcp gateway; do
  $KUBECTL -n "$ns" rollout status "deployment/$deployment" --timeout=5m
done

$KUBECTL -n "$ns" get pods -o wide
echo "Plaza is deployed."
