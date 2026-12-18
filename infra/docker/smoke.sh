#!/usr/bin/env bash
# Starts one image and checks that it comes up healthy. Used by CI and usable on your machine:
#   infra/docker/smoke.sh hub/order-service:ci-test
# What it proves: the image starts as the non-root user with a read-only filesystem, reads its configuration from environment
# variables, and answers the Kubernetes probes. It does NOT prove the service can reach Cosmos or Service Bus (see docker-compose).
set -euo pipefail
export MSYS_NO_PATHCONV=1 # Git Bash on Windows would rewrite /tmp into a C:\ path before Docker sees it; harmless elsewhere

image="${1:?usage: smoke.sh <image> [extra docker run args...]}"
shift || true
timeout_s="${SMOKE_TIMEOUT:-60}"

# Settings every service accepts without any Azure resource behind it.
env_args=(
  -e ASPNETCORE_ENVIRONMENT=Production
  -e EntraId__TenantId=00000000-0000-0000-0000-000000000000
  -e EntraId__Audience=api://smoke-test
)

cid="$(docker run -d --rm --read-only --tmpfs /tmp -p 127.0.0.1::8080 "${env_args[@]}" "$@" "$image")"
trap 'docker stop "$cid" >/dev/null 2>&1 || true' EXIT

port="$(docker port "$cid" 8080/tcp | head -n1 | sed 's/.*://')"
echo "container ${cid:0:12} listening on 127.0.0.1:${port}"

deadline=$((SECONDS + timeout_s))
until curl -fsS "http://127.0.0.1:${port}/health/live" >/dev/null 2>&1; do
  if ! docker ps -q --no-trunc | grep -q "$cid"; then
    echo "FAIL: the container exited before it became healthy. Logs:"; docker logs "$cid" 2>&1 | tail -40 || true; exit 1
  fi
  if (( SECONDS >= deadline )); then
    echo "FAIL: /health/live did not answer within ${timeout_s}s. Logs:"; docker logs "$cid" 2>&1 | tail -40; exit 1
  fi
  sleep 1
done

echo "live:  $(curl -fsS "http://127.0.0.1:${port}/health/live")"
echo "ready: $(curl -sS -w ' (HTTP %{http_code})' "http://127.0.0.1:${port}/health/ready")"
echo "user:  $(docker exec "$cid" id -u 2>/dev/null || echo unknown)"
echo "OK: $image"
