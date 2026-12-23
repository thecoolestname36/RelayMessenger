#!/usr/bin/env bash
# Starts a throw-away local stack for the regression run: the relay (Development), the store, Relay Services (a fresh state folder and a
# fresh admin key), a fake push service, the web client host and headless Chromium with its DevTools port. Everything it writes goes to run/
# (git-ignored). Stop it with stop-stack.sh.
#   start-stack.sh               the relay is a relay alone: nothing on msh/ needs an approval
#   start-stack.sh --registered  the relay has Relay Services registered (Approval:Url), with a shared key made for the run
# Several stacks can run side by side (run-all.sh does): RELAY_PORT, RADIO_PORT, SERVICES_PORT, STORE_PORT, FAKEPUSH_PORT, CDP_PORT and REG_RUN (its run folder) tell them
# apart. They share one build and one client host: the others set NO_BUILD=1 and NO_CLIENT=1.
set -euo pipefail
REGISTERED=0
case "${1:-}" in "") ;; --registered) REGISTERED=1;; *) echo "usage: start-stack.sh [--registered]" >&2; exit 2;; esac
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
REPO="$(cd "$PROJECT/.." && pwd)"
RUN="${REG_RUN:-$PROJECT/run}"
CDP_PORT="${CDP_PORT:-9333}"; RELAY_PORT="${RELAY_PORT:-5000}"; RADIO_PORT="${RADIO_PORT:-1883}"
SERVICES_PORT="${SERVICES_PORT:-5100}"; STORE_PORT="${STORE_PORT:-5200}"; FAKEPUSH_PORT="${FAKEPUSH_PORT:-5199}"
export SERVICES_PORT STORE_PORT FAKEPUSH_PORT
NO_BUILD="${NO_BUILD:-}"; NO_CLIENT="${NO_CLIENT:-}"
PORTS=("$RELAY_PORT" "$RADIO_PORT" "$SERVICES_PORT" "$STORE_PORT" "$FAKEPUSH_PORT" "$CDP_PORT"); [ -n "$NO_CLIENT" ] || PORTS+=(5001)

for port in "${PORTS[@]}"; do
  if ss -ltn | grep -q ":$port "; then echo "Port $port is in use: stop whatever runs there (or stop-stack.sh) first." >&2; exit 1; fi
done

mkdir -p "$RUN"
rm -rf "$RUN/state" "$RUN/vapid.key" "$RUN/approval.key" "$RUN/fakepush.jsonl" "$RUN/chrome-profile" "$RUN"/*.log "$RUN"/*.pid
# The client is stamped with a fixed release (16-update.mjs relies on it): a "dev" build never offers an update.
[ -n "$NO_BUILD" ] || dotnet build "$REPO/RelayMessenger.sln" --nologo -v q -p:RelayReleaseVersion=20000101000000 | grep -E 'Warning\(s\)|Error\(s\)'
dotnet run --no-build --project "$PROJECT" -- keygen "$RUN" > /dev/null
# The key the relay asks Relay Services with, made like the other keys. The file marks the stack as registered: start-relay.sh and
# start-services.sh (and a script, through lib.mjs REGISTERED) read it, so a restarted server keeps the stack's kind.
[ "$REGISTERED" -eq 0 ] || head -c 32 /dev/urandom | base64 -w0 | tr '+/' '-_' | tr -d '=' > "$RUN/approval.key"

# Each process gets its own session (setsid), so stop-stack.sh can end it with its children.
REG_RUN="$RUN" RELAY_PORT="$RELAY_PORT" RADIO_PORT="$RADIO_PORT" "$PROJECT/scripts/start-relay.sh"
# The store, before Relay Services: without it there is no history. It listens on loopback and keeps everything in memory.
ASPNETCORE_ENVIRONMENT=Development Kestrel__Endpoints__Store__Url="http://127.0.0.1:$STORE_PORT" \
  setsid dotnet run --no-build --project "$REPO/RelayMessenger.Server.Store/RelayMessenger.Server.Store.csproj" --no-launch-profile > "$RUN/store.log" 2>&1 < /dev/null &
echo $! > "$RUN/store.pid"
REG_RUN="$RUN" RELAY_PORT="$RELAY_PORT" SERVICES_PORT="$SERVICES_PORT" FAKEPUSH_PORT="$FAKEPUSH_PORT" "$PROJECT/scripts/start-services.sh"
# The fake push service: records the Web Push POSTs Services sends (read with the tool's pushlog command or GET /received).
REG_RUN="$RUN" FAKEPUSH_PORT="$FAKEPUSH_PORT" setsid dotnet run --no-build --project "$PROJECT" -- fakepush > "$RUN/fakepush.log" 2>&1 < /dev/null &
echo $! > "$RUN/fakepush.pid"
if [ -z "$NO_CLIENT" ]; then
  setsid dotnet run --no-build --project "$REPO/RelayMessenger.Client/RelayMessenger.Client.csproj" --launch-profile lan > "$RUN/client.log" 2>&1 &
  echo $! > "$RUN/client.pid"
fi

CHROME="${CHROME:-$(command -v chromium || command -v chromium-browser || command -v google-chrome || true)}"
[ -n "$CHROME" ] || { echo "No Chromium found: set CHROME." >&2; exit 1; }
# Software WebGL (SwiftShader): the map (MapLibre) needs WebGL 2, headless Chromium has no GPU. CHROME_GPU replaces the flags.
# The profile lives in run/ (not /tmp): snap Chromium has its own private /tmp.
setsid "$CHROME" --headless=new --no-sandbox ${CHROME_GPU:---use-angle=swiftshader --enable-unsafe-swiftshader} --remote-debugging-port="$CDP_PORT" --user-data-dir="$RUN/chrome-profile" about:blank > "$RUN/chrome.log" 2>&1 &
echo $! > "$RUN/chrome.pid"

for i in $(seq 1 120); do
  up=0; for port in "${PORTS[@]}"; do ss -ltn | grep -q ":$port " && up=$((up+1)); done
  [ "$up" -eq "${#PORTS[@]}" ] && { echo "Stack is up (relay :$RELAY_PORT/:$RADIO_PORT$([ "$REGISTERED" -eq 0 ] || echo " with Relay Services registered"), services :$SERVICES_PORT, store :$STORE_PORT, fake push :$FAKEPUSH_PORT, client :5001, Chromium DevTools :$CDP_PORT)."; exit 0; }
  sleep 1
done
echo "The stack did not come up: see $RUN/*.log" >&2; exit 1
