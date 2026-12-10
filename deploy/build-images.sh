#!/usr/bin/env bash
# Builds the container image of every Plaza service into the local Docker daemon, tagged
# with $1 (default: local), and writes the image map that deploy/kind/deploy.sh reads.
#
#   deploy/build-images.sh [tag] [image-map-file]
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
tag=${1:-local}
map=${2:-$root/deploy/.generated/images.local}

# Project name -> image name (the SDK derives it from the project, see src/Directory.Build.props).
projects=(Catalog Inventory Orders Payments PaymentProvider Notifications Assistant Mcp Gateway)

mkdir -p "$(dirname "$map")"
: > "$map"
for project in "${projects[@]}"; do
  image="plaza-$(echo "$project" | tr '[:upper:]' '[:lower:]')"
  echo "::group::$image"
  dotnet publish "$root/src/Plaza.$project" --configuration Release \
    -t:PublishContainer -p:ContainerImageTag="$tag" --nologo --verbosity quiet
  echo "::endgroup::"
  echo "$image=$image:$tag" >> "$map"
done

echo "Built ${#projects[@]} images; map in $map"
