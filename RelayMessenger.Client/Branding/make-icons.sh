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
cp "$HERE/icon.html" "$HERE/artwork.png" "$WORK/"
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
rm -rf "$WORK"
