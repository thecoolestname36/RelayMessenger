#!/usr/bin/env bash
# Starts a throw-away local stack for the regression run: the relay (Development, a fresh state file and a fresh admin
# key), the web client host and headless Chromium with its DevTools port. Everything it writes goes to run/
# (git-ignored). Stop it with stop-stack.sh.
set -euo pipefail
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
REPO="$(cd "$PROJECT/.." && pwd)"
RUN="$PROJECT/run"
CDP_PORT="${CDP_PORT:-9333}"

for port in 5000 5001 1883 "$CDP_PORT"; do
  if ss -ltn | grep -q ":$port "; then echo "Port $port is in use: stop whatever runs there (or stop-stack.sh) first." >&2; exit 1; fi
done

mkdir -p "$RUN"
rm -rf "$RUN/leases.json" "$RUN/chrome-profile" "$RUN"/*.log "$RUN"/*.pid
# The client is stamped with a fixed release (16-update.mjs relies on it): a "dev" build never offers an update.
dotnet build "$REPO/RelayMessenger.sln" --nologo -v q -p:RelayReleaseVersion=20000101000000 | grep -E 'Warning\(s\)|Error\(s\)'
dotnet run --no-build --project "$PROJECT" -- keygen "$RUN" > /dev/null
ADMIN_PUB="$(cat "$RUN/admin.pub")"

# Each process gets its own session (setsid), so stop-stack.sh can end it with its children.
ASPNETCORE_ENVIRONMENT=Development History__StateFile="$RUN/leases.json" RelayAdmin__AdminKeys__0="$ADMIN_PUB" \
  setsid dotnet run --no-build --project "$REPO/RelayMessenger.Server/RelayMessenger.Server.csproj" --no-launch-profile > "$RUN/relay.log" 2>&1 &
echo $! > "$RUN/relay.pid"
setsid dotnet run --no-build --project "$REPO/RelayMessenger.Client/RelayMessenger.Client.csproj" --launch-profile lan > "$RUN/client.log" 2>&1 &
echo $! > "$RUN/client.pid"

CHROME="${CHROME:-$(command -v chromium || command -v chromium-browser || command -v google-chrome || true)}"
[ -n "$CHROME" ] || { echo "No Chromium found: set CHROME." >&2; exit 1; }
# Software WebGL (SwiftShader): the map (MapLibre) needs WebGL 2, headless Chromium has no GPU. CHROME_GPU replaces the flags.
# The profile lives in run/ (not /tmp): snap Chromium has its own private /tmp.
setsid "$CHROME" --headless=new --no-sandbox ${CHROME_GPU:---use-angle=swiftshader --enable-unsafe-swiftshader} --remote-debugging-port="$CDP_PORT" --user-data-dir="$RUN/chrome-profile" about:blank > "$RUN/chrome.log" 2>&1 &
echo $! > "$RUN/chrome.pid"

for i in $(seq 1 120); do
  up=0; for port in 5000 5001 1883 "$CDP_PORT"; do ss -ltn | grep -q ":$port " && up=$((up+1)); done
  [ "$up" -eq 4 ] && { echo "Stack is up (relay :5000/:1883, client :5001, Chromium DevTools :$CDP_PORT)."; exit 0; }
  sleep 1
done
echo "The stack did not come up: see $RUN/*.log" >&2; exit 1
