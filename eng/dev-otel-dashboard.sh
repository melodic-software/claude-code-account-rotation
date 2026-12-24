#!/usr/bin/env bash
set -euo pipefail

ui_port="${ASPIRE_UI_PORT:-18888}"
otlp_http_port="${ASPIRE_OTLP_HTTP_PORT:-4318}"
container_name="${ASPIRE_CONTAINER_NAME:-ccar-aspire-dashboard}"
image="${ASPIRE_IMAGE:-mcr.microsoft.com/dotnet/aspire-dashboard:9.1@sha256:bd9d365a596747a7d5eaf68f3d755a527cde4b0be0bc0547894566c16fa204c5}"
detach=0

for arg in "$@"; do
  case "$arg" in
    -d | --detach)
      detach=1
      ;;
    -h | --help)
      printf 'Usage: %s [-d|--detach]\n' "$0"
      printf 'Launches the .NET Aspire Dashboard bound strictly to 127.0.0.1.\n'
      printf 'Environment overrides: CONTAINER_RUNTIME, ASPIRE_UI_PORT (18888), ASPIRE_OTLP_HTTP_PORT (4318), ASPIRE_CONTAINER_NAME, ASPIRE_IMAGE.\n'
      exit 0
      ;;
    *)
      printf 'Unknown argument: %s\n' "$arg" >&2
      exit 2
      ;;
  esac
done

runtime="${CONTAINER_RUNTIME:-}"
if [[ -z "$runtime" ]]; then
  if command -v docker >/dev/null 2>&1; then
    runtime="docker"
  elif command -v podman >/dev/null 2>&1; then
    runtime="podman"
  else
    printf 'Error: neither docker nor podman was found on PATH.\n' >&2
    exit 1
  fi
fi

printf 'Starting Aspire Dashboard (%s) via %s...\n' "$image" "$runtime"
printf 'Aspire Dashboard UI: http://127.0.0.1:%s\n' "$ui_port"
printf 'OTLP/HTTP JSON port: http://127.0.0.1:%s\n' "$otlp_http_port"
printf 'Browser login token prints to container logs (e.g. %s logs %s).\n' "$runtime" "$container_name"
printf '\nExport before launching CCAR:\n'
printf '  CCAR_OTLP_ENDPOINT=http://127.0.0.1:%s\n\n' "$otlp_http_port"

run_args=(
  run --rm
  --name "$container_name"
  -p "127.0.0.1:${ui_port}:18888"
  -p "127.0.0.1:${otlp_http_port}:18890"
  -e "DOTNET_DASHBOARD_OTLP_HTTP_ENDPOINT_URL=http://+:18890"
)

if [[ "$detach" -eq 1 ]]; then
  run_args+=(-d)
fi

run_args+=("$image")

exec "$runtime" "${run_args[@]}"
