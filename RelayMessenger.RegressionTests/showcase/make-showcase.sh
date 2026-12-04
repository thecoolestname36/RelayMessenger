#!/usr/bin/env bash
# Rebuilds the README showcase image (docs/images/showcase.png): a fresh local stack with GPU emulation (so Google Maps
# draws tiles; needs the Maps key in the client's git-ignored wwwroot/appsettings.Local.json), the made-up mesh from
# showcase.mjs, then compose.html rendered by headless Chromium. Everything else stays in run/ (git-ignored).
set -euo pipefail
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
REPO="$(cd "$PROJECT/.." && pwd)"
OUT="$PROJECT/run/showcase"

"$PROJECT/scripts/stop-stack.sh" > /dev/null
CHROME_GPU="--use-angle=swiftshader --enable-unsafe-swiftshader" "$PROJECT/scripts/start-stack.sh"
trap '"$PROJECT/scripts/stop-stack.sh" > /dev/null' EXIT
rm -rf "$OUT"
node "$PROJECT/showcase/showcase.mjs"

cp "$PROJECT/showcase/compose.html" "$REPO/RelayMessenger.Client/wwwroot/icon-512.png" "$OUT/"
CHROME="${CHROME:-$(command -v chromium || command -v chromium-browser || command -v google-chrome)}"
"$CHROME" --headless=new --no-sandbox --disable-gpu --hide-scrollbars --user-data-dir="$PROJECT/run/chrome-compose" \
  --window-size=1600,900 --force-device-scale-factor=1.25 --screenshot="$OUT/showcase.png" "file://$OUT/compose.html" > /dev/null 2>&1
mkdir -p "$REPO/docs/images"
cp "$OUT/showcase.png" "$REPO/docs/images/showcase.png"
echo "Wrote docs/images/showcase.png"
