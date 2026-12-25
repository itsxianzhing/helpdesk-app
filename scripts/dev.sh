#!/usr/bin/env bash
set -uo pipefail

cd "$(dirname "$0")/.."

pids=()

cleanup() {
  trap - INT TERM EXIT
  for pid in "${pids[@]}"; do
    kill "$pid" 2>/dev/null || true
  done
  wait 2>/dev/null || true
}

trap cleanup INT TERM EXIT

dotnet run --project Helpdesk.Api &
pids+=($!)

npm --prefix helpdesk-web run dev &
pids+=($!)

wait -n "${pids[@]}"
status=$?
cleanup
exit "$status"
