#!/usr/bin/env bash
# Starts (or with --restart, stops and starts again) the relay of a stack, with the environment start-stack.sh runs in.
# On a registered stack ($REG_RUN/approval.key, start-stack.sh --registered) the relay asks the stack's Relay Services (Approval:Url,
# Approval:Key); otherwise both are empty and it is a relay alone, whatever the project's local settings say.
# The relay keeps no state. Relay Services is a separate process: start-services.sh (same options). Add --with-services to
# --stop, --start, --wait or --restart here to do both (the relay first, Services after it; stopped in the reverse order).
#   start-relay.sh [--stop|--start|--wait|--restart] [--with-services]
set -euo pipefail
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
REPO="$(cd "$PROJECT/.." && pwd)"
RUN="${REG_RUN:-$PROJECT/run}"
RELAY_PORT="${RELAY_PORT:-5000}"; RADIO_PORT="${RADIO_PORT:-1883}"; SERVICES_PORT="${SERVICES_PORT:-5100}"
MODE="${1:-}"; BOTH=0
for a in "$@"; do [ "$a" = --with-services ] && BOTH=1; done
[ "$MODE" != --with-services ] || MODE=""

[ "$BOTH" -eq 0 ] || { [ "$MODE" != --stop ] && [ "$MODE" != --restart ] || "$PROJECT/scripts/start-services.sh" --stop; }
if [ "$MODE" = --stop ] || [ "$MODE" = --restart ]; then
  if [ -f "$RUN/relay.pid" ]; then
    pg="$(cat "$RUN/relay.pid")"
    kill -- -"$pg" 2>/dev/null || true
    for _ in $(seq 1 50); do kill -0 -- -"$pg" 2>/dev/null || break; sleep 0.2; done
    kill -9 -- -"$pg" 2>/dev/null || true
    rm -f "$RUN/relay.pid"
  fi
  [ "$MODE" = --restart ] || exit 0
fi

APPROVAL_URL=""; APPROVAL_KEY=""
if [ -f "$RUN/approval.key" ]; then APPROVAL_URL="http://127.0.0.1:$SERVICES_PORT"; APPROVAL_KEY="$(cat "$RUN/approval.key")"; fi
# Its own session (setsid), so stop-stack.sh can end it with its children.
ASPNETCORE_ENVIRONMENT=Development Approval__Url="$APPROVAL_URL" Approval__Key="$APPROVAL_KEY" \
  Kestrel__Endpoints__Web__Url="http://*:$RELAY_PORT" Kestrel__Endpoints__Radio__Url="http://*:$RADIO_PORT" \
  setsid dotnet run --no-build --project "$REPO/RelayMessenger.Server.Relay/RelayMessenger.Server.Relay.csproj" --no-launch-profile >> "$RUN/relay.log" 2>&1 < /dev/null &
echo $! > "$RUN/relay.pid"
if [ "$MODE" = --wait ] || [ "$MODE" = --restart ]; then
  up=0
  for _ in $(seq 1 60); do ss -ltn | grep -q ":$RELAY_PORT " && ss -ltn | grep -q ":$RADIO_PORT " && { up=1; break; }; sleep 0.5; done
  [ "$up" -eq 1 ] || { echo "The relay did not come up: see $RUN/relay.log" >&2; exit 1; }
fi
[ "$BOTH" -eq 0 ] || "$PROJECT/scripts/start-services.sh" "${MODE:---start}"
