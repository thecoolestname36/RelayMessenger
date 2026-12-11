#!/usr/bin/env bash
# Starts (or with --restart, stops and starts again) the relay of a stack, with the environment start-stack.sh runs in: the
# same admin key and state file, so kept channels and leases survive a restart and the stored history does not.
set -euo pipefail
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
REPO="$(cd "$PROJECT/.." && pwd)"
RUN="${REG_RUN:-$PROJECT/run}"
RELAY_PORT="${RELAY_PORT:-5000}"; RADIO_PORT="${RADIO_PORT:-1883}"

if [ "${1:-}" = --stop ] || [ "${1:-}" = --restart ]; then
  pg="$(cat "$RUN/relay.pid")"
  kill -- -"$pg" 2>/dev/null || true
  for _ in $(seq 1 50); do kill -0 -- -"$pg" 2>/dev/null || break; sleep 0.2; done
  kill -9 -- -"$pg" 2>/dev/null || true
  [ "$1" = --restart ] || exit 0
fi

# Its own session (setsid), so stop-stack.sh can end it with its children.
ASPNETCORE_ENVIRONMENT=Development History__StateFile="$RUN/leases.json" RelayAdmin__AdminKeys__0="$(cat "$RUN/admin.pub")" \
  Kestrel__Endpoints__Web__Url="http://*:$RELAY_PORT" Kestrel__Endpoints__Radio__Url="http://*:$RADIO_PORT" \
  setsid dotnet run --no-build --project "$REPO/RelayMessenger.Server/RelayMessenger.Server.csproj" --no-launch-profile >> "$RUN/relay.log" 2>&1 < /dev/null &
echo $! > "$RUN/relay.pid"
[ "${1:-}" != --wait ] && [ "${1:-}" != --restart ] && exit 0
for _ in $(seq 1 60); do ss -ltn | grep -q ":$RELAY_PORT " && ss -ltn | grep -q ":$RADIO_PORT " && exit 0; sleep 0.5; done
echo "The relay did not come up: see $RUN/relay.log" >&2; exit 1
