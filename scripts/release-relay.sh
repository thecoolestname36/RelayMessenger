#!/usr/bin/env bash
# relay-release.sh: installs (on its first run) and releases the RelayMessenger relay on this server.
# A personal utility, run it as yourself (it asks for sudo where it needs it):
#
#   ./relay-release.sh              # the newest v* tag on main (scripts/release-tag.sh), build, ask (Y/n), switch, restart; rolls back if the relay does not start
#   ./relay-release.sh --no-pull    # build what is checked out now, tag or not
#   ./relay-release.sh --rollback   # switch back to the previous release
#   ./relay-release.sh --list       # show the releases
#
# First run also: creates the service account (unless RUN_AS is you), the folders and the systemd unit. The relay keeps no
# state (kept channels, approvals and leases live in Relay Services: release-services.sh).
#
# The relay's settings come from RelayMessenger.Server.Relay/appsettings.Production.json in the clone (git-ignored);
# dotnet publish copies it into every release. It holds the device login and the service accounts Relay Services connects with.
set -euo pipefail

REPO="${REPO:-$HOME/git/thecoolestname36/RelayMessenger}"
RUN_AS="${RUN_AS:-relaymessenger}"   # the account the relay runs as: a dedicated service account (created), or e.g. RUN_AS=$USER
SERVICE="${SERVICE:-relaymessenger}"
APP_DIR="${APP_DIR:-/var/www/RelayMessenger}"     # releases/<UTC time>/ and "current" -> the live one
UNIT_FILE="${UNIT_FILE:-/etc/systemd/system/$SERVICE.service}"
KEEP="${KEEP:-5}"                                  # releases kept (the live one always is)

ME="$(id -un)"
RELEASES="$APP_DIR/releases"
CURRENT="$APP_DIR/current"
die() { echo "relay-release: $*" >&2; exit 1; }
say() { echo "relay-release: $*"; }
[ "$ME" != root ] || die "run it as yourself, not root (it uses sudo where needed)"

# ---- first run: account, folders, systemd unit ----
install_service() {
  say "first run: installing the $SERVICE service (runs as $RUN_AS)"
  local dotnet; dotnet="$(readlink -f "$(command -v dotnet || true)")"
  [ -x "$dotnet" ] || die "dotnet not found: install the .NET 10 SDK (https://learn.microsoft.com/dotnet/core/install/linux)"
  "$dotnet" --list-sdks | grep -q '^10\.' || die "the .NET 10 SDK is needed"
  # The service cannot see home folders (ProtectHome), except read-only when it runs as you and dotnet is in yours.
  local protect_home=true
  case "$dotnet" in
    /home/*|/root/*)
      [ "$RUN_AS" = "$ME" ] || die "dotnet is at $dotnet, in a home folder the service account cannot read: install it system-wide, or use RUN_AS=$ME"
      protect_home=read-only ;;
  esac

  if ! id "$RUN_AS" > /dev/null 2>&1; then
    sudo useradd --system --no-create-home --shell /usr/sbin/nologin "$RUN_AS"
    say "created the service account $RUN_AS"
  fi
  local group; group="$(id -gn "$RUN_AS")"
  # Releases belong to you and are readable by the relay's group only; setgid (2750) gives new releases that group.
  sudo install -d -m 2750 -o "$ME" -g "$group" "$APP_DIR" "$RELEASES"

  sudo tee "$UNIT_FILE" > /dev/null <<EOF
[Unit]
Description=RelayMessenger relay (MQTT broker for Meshtastic radios and web clients)
After=network-online.target
Wants=network-online.target

[Service]
User=$RUN_AS
Group=$group
WorkingDirectory=$CURRENT
ExecStart=$dotnet $CURRENT/RelayMessenger.Server.Relay.dll
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
# Secrets may also live here instead of appsettings.Production.json (they win over it), e.g. RelayAuth__Device__Password=...
# Create it with: sudo install -m 600 /dev/null /etc/$SERVICE.env
EnvironmentFile=-/etc/$SERVICE.env
Restart=always
RestartSec=5
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=$protect_home
PrivateTmp=true

[Install]
WantedBy=multi-user.target
EOF
  sudo systemctl daemon-reload
  sudo systemctl enable "$SERVICE" > /dev/null
  say "installed $UNIT_FILE"
}

# ---- releases ----
restart() {
  sudo systemctl restart "$SERVICE"
  # Up and staying up: a bad setting makes it exit right after starting.
  sleep 2
  for _ in 1 2 3 4; do systemctl is-active --quiet "$SERVICE" || return 1; sleep 1; done
}
# A release from before the relay and Relay Services were split starts another dll. The unit names the dll, so it follows the
# release that goes live, in both directions (a first release on an old server, and a rollback to an old release). Only the
# dll in ExecStart is changed: anything else in the unit stays as it is.
point_unit_at() {
  local dll="" d have
  for d in RelayMessenger.Server.Relay.dll RelayMessenger.Server.dll; do [ -f "$1/$d" ] && { dll="$d"; break; }; done
  [ -n "$dll" ] || die "$1 holds no relay"
  have="$(sed -n 's#^ExecStart=.*/\(RelayMessenger\.Server[A-Za-z.]*\.dll\).*#\1#p' "$UNIT_FILE")"
  [ -n "$have" ] || die "$UNIT_FILE does not start a RelayMessenger dll: correct its ExecStart, or remove the file to have it installed again"
  [ "$have" != "$dll" ] || return 0
  sudo sed -i "/^ExecStart=/s#/$have#/$dll#" "$UNIT_FILE"
  sudo systemctl daemon-reload
  say "$UNIT_FILE now starts $dll (was $have)"
}
switch_to() { point_unit_at "$1" && ln -sfn "$1" "$CURRENT.tmp" && mv -T "$CURRENT.tmp" "$CURRENT"; }
releases() { ls -1d "$RELEASES"/*/ 2> /dev/null | sed 's:/$::' | sort; }

case "${1:-}" in
  --list)
    live="$(readlink -f "$CURRENT" 2> /dev/null || true)"
    for r in $(releases); do [ "$r" = "$live" ] && echo "$(basename "$r") $(cat "$r/COMMIT" 2> /dev/null)  (live)" || echo "$(basename "$r") $(cat "$r/COMMIT" 2> /dev/null)"; done
    exit 0 ;;
  --rollback)
    live="$(readlink -f "$CURRENT")"
    prev="$(releases | awk -v live="$live" '$0 == live { print last; exit } { last = $0 }')"
    [ -n "$prev" ] || die "no release before $(basename "$live")"
    if [ -t 0 ]; then read -r -p "Roll back to $(basename "$prev")? [Y/n] " answer; case "$answer" in ""|[Yy]|[Yy][Ee][Ss]) ;; *) exit 1 ;; esac
    else echo "not a terminal, so nothing was rolled back" >&2; exit 1; fi
    switch_to "$prev"
    restart || die "the relay did not start on $(basename "$prev") either: sudo journalctl -u $SERVICE -n 50"
    say "rolled back to $(basename "$prev")"
    exit 0 ;;
  --no-pull) PULL=0 ;;
  "") PULL=1 ;;
  *) die "unknown option $1 (see the top of this script)" ;;
esac

[ -d "$REPO/.git" ] || die "no clone at $REPO (set REPO=...)"
SETTINGS="$REPO/RelayMessenger.Server.Relay/appsettings.Production.json"
[ -f "$SETTINGS" ] || die "$SETTINGS is missing (the relay's production settings)"
if command -v python3 > /dev/null; then
  python3 -c 'import json,sys; json.load(open(sys.argv[1]))' "$SETTINGS" 2> /dev/null || die "$SETTINGS is not valid JSON"
fi

[ -f "$UNIT_FILE" ] || install_service

# shellcheck source=release-tag.sh
. "$REPO/scripts/release-tag.sh"
if [ "$PULL" -eq 1 ]; then checkout_release_tag "$REPO"; fi
COMMIT="$(release_label "$REPO")"   # "v0.2 <short commit>": in COMMIT, --list and the prompt
V="$(date -u +%Y%m%d%H%M%S)"
R="$RELEASES/$V"
say "building $COMMIT into $R"
dotnet publish "$REPO/RelayMessenger.Server.Relay/RelayMessenger.Server.Relay.csproj" -c Release -o "$R" --nologo -v q
rm -f "$R/appsettings.Development.json"   # never used in production
[ -f "$R/appsettings.Production.json" ] || die "the release has no appsettings.Production.json"
echo "$COMMIT" > "$R/COMMIT"
chmod -R u+rwX,g+rX,g-w,o-rwx "$R"        # readable by the relay's group, nobody else
[ "$(stat -c %G "$R")" = "$(id -gn "$RUN_AS")" ] || die "$R is not in the relay's group: is $RELEASES setgid (mode 2750)?"

# Nothing goes live without a yes (Enter = yes). Without a terminal nothing is switched.
confirm() {
  local answer
  [ -t 0 ] || { echo "$1: not a terminal, so nothing was switched (run it interactively)" >&2; return 1; }
  read -r -p "$1 [Y/n] " answer
  case "$answer" in ""|[Yy]|[Yy][Ee][Ss]) return 0 ;; *) return 1 ;; esac
}
if ! confirm "Switch the relay to $V ($COMMIT) and restart it?"; then
  rm -rf "$R"
  echo "not switched; $V was removed" >&2
  exit 1
fi

prev="$(readlink -f "$CURRENT" 2> /dev/null || true)"
switch_to "$R"
if restart; then
  say "$V ($COMMIT) is live"
else
  echo "relay-release: the relay did not start on $V; last log lines:" >&2
  sudo journalctl -u "$SERVICE" -n 30 --no-pager >&2 || true
  if [ -n "$prev" ] && [ -d "$prev" ]; then
    switch_to "$prev"
    if restart; then echo "relay-release: rolled back to $(basename "$prev")" >&2
    else echo "relay-release: $(basename "$prev") did not start either" >&2; fi
    rm -rf "$R"   # the failed build is not kept (its log is in the journal)
  fi
  exit 1
fi

# Keep the newest KEEP releases (never the live one).
live="$(readlink -f "$CURRENT")"
releases | head -n -"$KEEP" | while read -r old; do [ "$old" = "$live" ] || rm -rf "$old"; done
