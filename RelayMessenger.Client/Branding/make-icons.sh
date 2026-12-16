#!/usr/bin/env bash
# Regenerates the install icons in wwwroot/ from artwork.png (the three circles on transparency, the same drawing as
# favicon.png, which is not regenerated). The "any" icons are the bare circles like favicon.png; the maskable and Apple icons
# are a tile, because Android launchers and iOS need an opaque square. Needs headless Chromium.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
WWW="$HERE/../wwwroot"
CHROME="${CHROME:-$(command -v chromium || command -v chromium-browser || command -v google-chrome)}"
# Snap Chromium has a private /tmp: work next to this script (git-ignored folder).
WORK="$HERE/.render"
mkdir -p "$WORK"
cp "$HERE/icon.html" "$HERE/artwork.png" "$HERE/badge.html" "$WORK/"
render() { # <size> <kind> <file>
  "$CHROME" --headless=new --no-sandbox --disable-gpu --hide-scrollbars --user-data-dir="$WORK/profile" \
    --default-background-color=00000000 --force-device-scale-factor=1 --window-size="$1,$1" \
    --screenshot="$WORK/$3" "file://$WORK/icon.html?size=$1&kind=$2" > /dev/null 2>&1
  cp "$WORK/$3" "$WWW/$3"
  echo "wwwroot/$3 ($1 px, $2)"
}
render 512 any icon-512.png
render 192 any icon-192.png
render 512 maskable icon-maskable-512.png
render 192 maskable icon-maskable-192.png
render 180 apple apple-touch-icon.png
# The notification badge (service-worker.js) has its own drawing: only its transparency shows.
"$CHROME" --headless=new --no-sandbox --disable-gpu --user-data-dir="$WORK/profile" --virtual-time-budget=2000 \
  --dump-dom "file://$WORK/badge.html" 2>/dev/null | grep -o 'base64,[A-Za-z0-9+/=]*' | tail -1 | cut -d, -f2 | base64 -d > "$WORK/badge-96.png"
[ -s "$WORK/badge-96.png" ] || { echo "badge-96.png was not drawn" >&2; exit 1; }
cp "$WORK/badge-96.png" "$WWW/badge-96.png"
echo "wwwroot/badge-96.png (96 px)"
rm -rf "$WORK"
