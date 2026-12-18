#!/usr/bin/env bash
# release-services.sh: installs (on its first run) and releases RelayMessenger Relay Services (Access, History, Push) on this
# server. A personal utility, like release-relay.sh. Run it as yourself (it asks for sudo where it needs it):
#
#   ./release-services.sh              # the newest v* tag on main (scripts/release-tag.sh), build, ask (Y/n), switch, restart; rolls back if the service does not start
#   ./release-services.sh --no-pull    # build what is checked out now, tag or not
#   ./release-services.sh --rollback   # switch back to the previous release
#   ./release-services.sh --list       # show the releases
#
# First run also: creates the service account (unless RUN_AS is you), the folders and the systemd unit.
#
# The settings come from RelayMessenger.Server.Services/appsettings.Production.json in the clone (git-ignored), as the
# relay's do; dotnet publish copies it into every release. A blank VAPID private key is generated into that file in the
# clone before the build, so there is nothing to copy back. Without the file, a template is written to edit. It holds the
# admin keys (Access:AdminKeys), the allowed web origins (Services:AllowedOrigins; empty refuses every browser), the relay
# address (Services:RelayUrl) and the History and Push service accounts, which must exist in the relay's settings too
# (RelayAuth:Services). Never reuse the device login: Services would become a radio that can publish.
#
# BACK THAT FILE UP: it holds the VAPID private key, and a new key voids every subscription.
#
# The state (access.json, history.json, push.json, subscriptions.json) is kept in STATE_DIR, outside the releases.
#
# The service listens on http://localhost:5100 (Kestrel:Endpoints:Web:Url); browsers need it over HTTPS, so put a tunnel
# or reverse proxy in front, without client-certificate requests (they break SignalR as they broke wss on the relay).
set -euo pipefail

REPO="${REPO:-$HOME/git/thecoolestname36/RelayMessenger}"
RUN_AS="${RUN_AS:-relaymessenger-services}"   # the account the service runs as: a dedicated service account (created), or e.g. RUN_AS=$USER
SERVICE="${SERVICE:-relaymessenger-services}"
APP_DIR="${APP_DIR:-/var/www/RelayMessengerServices}"      # releases/<UTC time>/ and "current" -> the live one
STATE_DIR="${STATE_DIR:-/var/lib/relaymessenger-services}" # access.json, history.json, push.json, subscriptions.json, outside the releases so they survive them
UNIT_FILE="${UNIT_FILE:-/etc/systemd/system/$SERVICE.service}"
KEEP="${KEEP:-5}"                                           # releases kept (the live one always is)

ME="$(id -un)"
RELEASES="$APP_DIR/releases"
CURRENT="$APP_DIR/current"
die() { echo "release-services: $*" >&2; exit 1; }
say() { echo "release-services: $*"; }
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
  # Releases belong to you and are readable by the service's group only; setgid (2750) gives new releases that group.
  sudo install -d -m 2750 -o "$ME" -g "$group" "$APP_DIR" "$RELEASES"
  sudo install -d -m 700 -o "$RUN_AS" -g "$group" "$STATE_DIR"   # the service's own: no one else (but root) gets in

  sudo tee "$UNIT_FILE" > /dev/null <<EOF
[Unit]
Description=RelayMessenger Relay Services (access, history, Web Push)
After=network-online.target
Wants=network-online.target

[Service]
User=$RUN_AS
Group=$group
WorkingDirectory=$CURRENT
ExecStart=$dotnet $CURRENT/RelayMessenger.Server.Services.dll
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
Environment=Services__StateDirectory=$STATE_DIR
# Secrets may also live here instead of appsettings.Production.json (they win over it), e.g. Push__Vapid__PrivateKey=...
# Create it with: sudo install -m 600 /dev/null /etc/$SERVICE.env
EnvironmentFile=-/etc/$SERVICE.env
Restart=always
RestartSec=5
UMask=0077
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=$protect_home
PrivateTmp=true
ReadWritePaths=$STATE_DIR

[Install]
WantedBy=multi-user.target
EOF
  sudo systemctl daemon-reload
  sudo systemctl enable "$SERVICE" > /dev/null
  say "installed $UNIT_FILE"
}

# ---- settings: the clone's appsettings.Production.json ----
check_settings() {
  command -v python3 > /dev/null || die "python3 is needed"
  if [ ! -f "$SETTINGS" ]; then
    (umask 077; cat > "$SETTINGS" <<'EOF'
{
  "Services": {
    "RelayUrl": "wss://relay.example.com/msh",
    "AllowedOrigins": [ "https://app.example.com" ]
  },
  "Access": { "AdminKeys": [ "ADMIN-PUBLIC-KEY-BASE64.example.com" ] },
  "History": { "Relay": { "Username": "history", "Password": "CHANGE-ME.example.com" } },
  "Push": {
    "Enabled": true,
    "VapidSubject": "mailto:you@example.com",
    "Vapid": { "PrivateKey": "" },
    "Relay": { "Username": "push", "Password": "CHANGE-ME.example.com" }
  }
}
EOF
    )
    die "wrote a template to $SETTINGS: edit it, then run this again"
  fi
  ! grep -q 'example\.com' "$SETTINGS" || die "$SETTINGS still has the template's example.com values"
  python3 -I -c 'import json,sys; json.load(open(sys.argv[1], encoding="utf-8-sig"))' "$SETTINGS" 2> /dev/null \
    || die "$SETTINGS is not valid JSON (no comments)"
}

# Fills a blank VAPID key in place. The file is only rewritten when something was blank.
generate_keys() {
  python3 -I - "$SETTINGS" <<'EOF'
import base64, json, os, secrets, sys

path = sys.argv[1]
with open(path, encoding="utf-8-sig") as f:
    root = json.load(f)

def key(obj, name):  # .NET reads setting names without regard to case
    return next((k for k in obj if k.lower() == name.lower()), name)

def new_key(size):
    return base64.urlsafe_b64encode(secrets.token_bytes(size)).decode().rstrip("=")

push = root.setdefault(key(root, "Push"), {})
made = []
vapid = push.setdefault(key(push, "Vapid"), {})
field = key(vapid, "PrivateKey")
if not vapid.get(field):
    vapid[field] = new_key(32)
    made.append("the VAPID private key (back the file up)")

if made:
    text = json.dumps(root, indent=2, ensure_ascii=False) + "\n"
    os.chmod(path, 0o600)
    with open(path, "w", encoding="utf-8") as f:
        f.write(text)
    for what in made:
        print("release-services: generated " + what + " in " + path)
EOF
}

# ---- releases ----
restart() {
  sudo systemctl restart "$SERVICE"
  # Up and staying up: a bad setting makes it exit right after starting.
  sleep 2
  for _ in 1 2 3 4; do systemctl is-active --quiet "$SERVICE" || return 1; sleep 1; done
}
switch_to() { ln -sfn "$1" "$CURRENT.tmp" && mv -T "$CURRENT.tmp" "$CURRENT"; }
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
    restart || die "the service did not start on $(basename "$prev") either: sudo journalctl -u $SERVICE -n 50"
    say "rolled back to $(basename "$prev")"
    exit 0 ;;
  --no-pull) PULL=0 ;;
  "") PULL=1 ;;
  *) die "unknown option $1 (see the top of this script)" ;;
esac

[ -d "$REPO/.git" ] || die "no clone at $REPO (set REPO=...)"
SETTINGS="$REPO/RelayMessenger.Server.Services/appsettings.Production.json"
check_settings

[ -f "$UNIT_FILE" ] || install_service

# shellcheck source=release-tag.sh
. "$REPO/scripts/release-tag.sh"
if [ "$PULL" -eq 1 ]; then checkout_release_tag "$REPO"; fi
COMMIT="$(release_label "$REPO")"   # "v3.5.1 833684b": in COMMIT, --list and the prompt
V="$(date -u +%Y%m%d%H%M%S)"
R="$RELEASES/$V"
generate_keys
say "building $COMMIT into $R"
dotnet publish "$REPO/RelayMessenger.Server.Services/RelayMessenger.Server.Services.csproj" -c Release -o "$R" --nologo -v q
# publish copies every .json in the project: of a clone's local files only the production settings belong in a release.
rm -f "$R/appsettings.Development.json" "$R/appsettings.Local.json" "$R"/subscriptions.json* "$R"/access.json* "$R"/history.json* "$R"/push.json*
[ -f "$R/appsettings.Production.json" ] || die "the release has no appsettings.Production.json"
echo "$COMMIT" > "$R/COMMIT"
chmod -R u+rwX,g+rX,g-w,o-rwx "$R"        # readable by the service's group, nobody else
[ "$(stat -c %G "$R")" = "$(id -gn "$RUN_AS")" ] || die "$R is not in the service's group: is $RELEASES setgid (mode 2750)?"

# Nothing goes live without a yes (Enter = yes). Without a terminal nothing is switched.
confirm() {
  local answer
  [ -t 0 ] || { echo "$1: not a terminal, so nothing was switched (run it interactively)" >&2; return 1; }
  read -r -p "$1 [Y/n] " answer
  case "$answer" in ""|[Yy]|[Yy][Ee][Ss]) return 0 ;; *) return 1 ;; esac
}
if ! confirm "Switch Relay Services to $V ($COMMIT) and restart it?"; then
  rm -rf "$R"
  echo "not switched; $V was removed" >&2
  exit 1
fi

prev="$(readlink -f "$CURRENT" 2> /dev/null || true)"
switch_to "$R"
if restart; then
  say "$V ($COMMIT) is live"
else
  echo "release-services: the service did not start on $V; last log lines:" >&2
  sudo journalctl -u "$SERVICE" -n 30 --no-pager >&2 || true
  if [ -n "$prev" ] && [ -d "$prev" ]; then
    switch_to "$prev"
    if restart; then echo "release-services: rolled back to $(basename "$prev")" >&2
    else echo "release-services: $(basename "$prev") did not start either" >&2; fi
    rm -rf "$R"   # the failed build is not kept (its log is in the journal)
  fi
  exit 1
fi

# Keep the newest KEEP releases (never the live one).
live="$(readlink -f "$CURRENT")"
releases | head -n -"$KEEP" | while read -r old; do [ "$old" = "$live" ] || rm -rf "$old"; done
