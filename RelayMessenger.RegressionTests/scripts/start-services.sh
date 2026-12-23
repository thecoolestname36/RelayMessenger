#!/usr/bin/env bash
# Starts (or with --restart, stops and starts again; --stop stops it alone) Relay Services of a stack: Development settings, the
# run's admin key as Access:AdminKeys, its own state folder ($REG_RUN/state, so approvals and subscriptions
# survive a restart), the stack's relay as Services:RelayUrl, the stack's store as Store:Url (history survives the restart there), on a
# registered stack the relay's shared key as Access:RelayKey, and the fake push service's origin as an allowed push endpoint.
#   start-services.sh [--stop|--start|--wait|--restart]
set -euo pipefail
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
REPO="$(cd "$PROJECT/.." && pwd)"
RUN="${REG_RUN:-$PROJECT/run}"
RELAY_PORT="${RELAY_PORT:-5000}"; SERVICES_PORT="${SERVICES_PORT:-5100}"; FAKEPUSH_PORT="${FAKEPUSH_PORT:-5199}"
STORE_PORT="${STORE_PORT:-5200}"
MODE="${1:-}"

if [ "$MODE" = --stop ] || [ "$MODE" = --restart ]; then
  if [ -f "$RUN/services.pid" ]; then
    pg="$(cat "$RUN/services.pid")"
    kill -- -"$pg" 2>/dev/null || true
    for _ in $(seq 1 50); do kill -0 -- -"$pg" 2>/dev/null || break; sleep 0.2; done
    kill -9 -- -"$pg" 2>/dev/null || true
    rm -f "$RUN/services.pid"
  fi
  [ "$MODE" = --restart ] || exit 0
fi

mkdir -p "$RUN/state"
# The VAPID key is made here, once per run (and kept over restarts): left to the host it would write appsettings.Local.json into the
# project folder, and the host's options factory runs twice in one process (see the report), failing on the second run.
[ -s "$RUN/vapid.key" ] || head -c 32 /dev/urandom | base64 -w0 | tr '+/' '-_' | tr -d '=' > "$RUN/vapid.key"
RELAY_KEY=""; [ ! -f "$RUN/approval.key" ] || RELAY_KEY="$(cat "$RUN/approval.key")"
# Its own session (setsid), so stop-stack.sh can end it with its children.
ASPNETCORE_ENVIRONMENT=Development Services__StateDirectory="$RUN/state" Services__RelayUrl="ws://127.0.0.1:$RELAY_PORT/msh" \
  Store__Url="http://127.0.0.1:$STORE_PORT" Access__RelayKey="$RELAY_KEY" \
  Access__AdminKeys__0="$(cat "$RUN/admin.pub")" Push__Vapid__PrivateKey="$(cat "$RUN/vapid.key")" Push__ExtraEndpointOrigins__0="http://127.0.0.1:$FAKEPUSH_PORT" \
  Kestrel__Endpoints__Web__Url="http://127.0.0.1:$SERVICES_PORT" \
  setsid dotnet run --no-build --project "$REPO/RelayMessenger.Server.Services/RelayMessenger.Server.Services.csproj" --no-launch-profile >> "$RUN/services.log" 2>&1 < /dev/null &
echo $! > "$RUN/services.pid"
if [ "$MODE" = --wait ] || [ "$MODE" = --restart ]; then
  # Ready = listening and every module's relay connection up.
  for _ in $(seq 1 90); do
    [ "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$SERVICES_PORT/health/ready" 2>/dev/null)" = 200 ] && exit 0
    sleep 0.5
  done
  echo "Services did not come up: see $RUN/services.log" >&2; exit 1
fi
