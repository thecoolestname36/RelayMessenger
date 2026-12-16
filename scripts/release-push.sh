#!/usr/bin/env bash
# release-push.sh: installs (on its first run) and releases the RelayMessenger push service on this server.
# A personal utility, like release-relay.sh. Run it as yourself (it asks for sudo where it needs it):
#
#   ./release-push.sh              # git pull, build, switch, restart; rolls back if the service does not start
#   ./release-push.sh --no-pull    # build what is checked out now
#   ./release-push.sh --rollback   # switch back to the previous release
#   ./release-push.sh --list       # show the releases
#
# First run also: creates the service account (unless RUN_AS is you), the folders and the systemd unit.
#
# The service's settings come from RelayMessenger.Push/appsettings.Production.json in the clone (git-ignored), as the
# relay's do; dotnet publish copies it into every release. Any blank ApiKey or VAPID private key is generated into that
# file in the clone before the build, so there is nothing to copy back. Without the file, a template is written to edit.
#
# BACK THAT FILE UP: it holds the VAPID private key, and a new key voids every subscription.
#
# The registered devices (subscriptions.json) are kept in STATE_DIR, outside the releases.
#
# The service listens on http://localhost:5100 (Kestrel:Endpoints:Web:Url); browsers need it over HTTPS, so put a tunnel
# or reverse proxy in front.
set -euo pipefail

REPO="${REPO:-$HOME/git/thecoolestname36/RelayMessenger}"
RUN_AS="${RUN_AS:-relaymessenger-push}"   # the account the service runs as: a dedicated service account (created), or e.g. RUN_AS=$USER
SERVICE="${SERVICE:-relaymessenger-push}"
APP_DIR="${APP_DIR:-/var/www/RelayMessengerPush}"      # releases/<UTC time>/ and "current" -> the live one
STATE_DIR="${STATE_DIR:-/var/lib/relaymessenger-push}" # subscriptions.json, outside the releases so it survives them
UNIT_FILE="${UNIT_FILE:-/etc/systemd/system/$SERVICE.service}"
KEEP="${KEEP:-5}"                                       # releases kept (the live one always is)

ME="$(id -un)"
RELEASES="$APP_DIR/releases"
CURRENT="$APP_DIR/current"
die() { echo "release-push: $*" >&2; exit 1; }
say() { echo "release-push: $*"; }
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
Description=RelayMessenger push service (Web Push for new channel messages)
After=network-online.target
Wants=network-online.target

[Service]
User=$RUN_AS
Group=$group
WorkingDirectory=$CURRENT
ExecStart=$dotnet $CURRENT/RelayMessenger.Push.dll
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
Environment=Push__SubscriptionFile=$STATE_DIR/subscriptions.json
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
  "Push": {
    "Relay": { "Url": "wss://relay.example.com/msh", "Region": "US" },
    "AllowedOrigins": [ "https://app.example.com" ],
    "VapidSubject": "mailto:you@example.com",
    "Vapid": { "PrivateKey": "" },
    "Channels": [
      { "Name": "LongFast", "Psk": "AQ==", "ApiKey": "" }
    ]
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

# Fills blank keys in place. The file is only rewritten when something was blank.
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
for channel in push.get(key(push, "Channels")) or []:
    field = key(channel, "ApiKey")
    if not channel.get(field):
        channel[field] = new_key(24)
        made.append('the ApiKey of channel "%s"' % channel.get(key(channel, "Name")))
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
        print("release-push: generated " + what + " in " + path)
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
    switch_to "$prev"
    restart || die "the service did not start on $(basename "$prev") either: sudo journalctl -u $SERVICE -n 50"
    say "rolled back to $(basename "$prev")"
    exit 0 ;;
  --no-pull) PULL=0 ;;
  "") PULL=1 ;;
  *) die "unknown option $1 (see the top of this script)" ;;
esac

[ -d "$REPO/.git" ] || die "no clone at $REPO (set REPO=...)"
SETTINGS="$REPO/RelayMessenger.Push/appsettings.Production.json"
check_settings

[ -f "$UNIT_FILE" ] || install_service

if [ "$PULL" -eq 1 ]; then git -C "$REPO" pull --ff-only; fi
COMMIT="$(git -C "$REPO" rev-parse --short HEAD)"
V="$(date -u +%Y%m%d%H%M%S)"
R="$RELEASES/$V"
generate_keys
say "building $COMMIT into $R"
dotnet publish "$REPO/RelayMessenger.Push/RelayMessenger.Push.csproj" -c Release -o "$R" --nologo -v q
# publish copies every .json in the project: of a clone's local files only the production settings belong in a release.
rm -f "$R/appsettings.Development.json" "$R/appsettings.Local.json" "$R"/subscriptions.json*
[ -f "$R/appsettings.Production.json" ] || die "the release has no appsettings.Production.json"
echo "$COMMIT" > "$R/COMMIT"
chmod -R u+rwX,g+rX,g-w,o-rwx "$R"        # readable by the service's group, nobody else
[ "$(stat -c %G "$R")" = "$(id -gn "$RUN_AS")" ] || die "$R is not in the service's group: is $RELEASES setgid (mode 2750)?"

prev="$(readlink -f "$CURRENT" 2> /dev/null || true)"
switch_to "$R"
if restart; then
  say "$V ($COMMIT) is live"
  say "channel ApiKeys for invite links are in $SETTINGS"
else
  echo "release-push: the service did not start on $V; last log lines:" >&2
  sudo journalctl -u "$SERVICE" -n 30 --no-pager >&2 || true
  if [ -n "$prev" ] && [ -d "$prev" ]; then
    switch_to "$prev"
    if restart; then echo "release-push: rolled back to $(basename "$prev")" >&2
    else echo "release-push: $(basename "$prev") did not start either" >&2; fi
    rm -rf "$R"   # the failed build is not kept (its log is in the journal)
  fi
  exit 1
fi

# Keep the newest KEEP releases (never the live one).
live="$(readlink -f "$CURRENT")"
releases | head -n -"$KEEP" | while read -r old; do [ "$old" = "$live" ] || rm -rf "$old"; done
