#!/usr/bin/env bash
# Builds the image of every cloud host from docker/hosts/Dockerfile.
#
#   deploy/build-images.sh [tag] [registry-prefix]
#
#   tag              image tag, default: the current commit's short sha
#   registry-prefix  e.g. ghcr.io/owner/retail-flow; default: retailflow (local only)
#
# PUSH=1 pushes each image after building it. Run from anywhere; it builds from the repo root.
set -euo pipefail
cd "$(dirname "$0")/.."

tag="${1:-$(git rev-parse --short HEAD)}"
prefix="${2:-retailflow}"
version="${VERSION:-0.0.0}"

# name | project | assembly
hosts=(
  "gateway|src/Hosts/RetailFlow.Gateway/RetailFlow.Gateway.csproj|RetailFlow.Gateway"
  "api|src/Hosts/RetailFlow.Api/RetailFlow.Api.csproj|RetailFlow.Api"
  "fiscal|src/Hosts/RetailFlow.Fiscal/RetailFlow.Fiscal.Host.csproj|RetailFlow.Fiscal.Host"
  "erp-connector|src/Hosts/RetailFlow.ErpConnector/RetailFlow.ErpConnector.csproj|RetailFlow.ErpConnector"
  "admin|src/Hosts/RetailFlow.Admin/RetailFlow.Admin.csproj|RetailFlow.Admin"
  "workers|src/Hosts/RetailFlow.Workers/RetailFlow.Workers.csproj|RetailFlow.Workers"
  "outbox-relay|src/Hosts/RetailFlow.OutboxRelay/RetailFlow.OutboxRelay.csproj|RetailFlow.OutboxRelay"
)

for entry in "${hosts[@]}"; do
  IFS='|' read -r name project assembly <<<"$entry"
  image="$prefix/$name:$tag"
  echo "==> $image"
  docker build -f docker/hosts/Dockerfile \
    --build-arg PROJECT="$project" --build-arg ASSEMBLY="$assembly" --build-arg VERSION="$version" \
    -t "$image" .
  if [[ "${PUSH:-0}" == 1 ]]; then docker push "$image"; fi
done
