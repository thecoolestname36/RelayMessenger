#!/usr/bin/env bash
# release-services.sh: installs (on its first run) and releases RelayMessenger Relay Services (Access, History, Push) on this
# server. A personal utility, like release-relaybroker.sh. Run it as yourself (it asks for sudo where it needs it):
#
#   scripts/release-services.sh              # the newest release/v* tag on main (release-tag.sh), build, ask (Y/n), switch, restart; back to the last one if it does not start
#   scripts/release-services.sh --no-pull    # build what is checked out now, tag or not
#   scripts/release-services.sh --rollback   # switch back to the previous release
#   scripts/release-services.sh --list       # show the releases
#   scripts/release-services.sh --key        # print the public key the relay needs (before the first release too: it makes the account and the key pair)
#
# First run also: creates the service account (unless RUN_AS is you), the folders and the systemd unit.
#
# The settings come from src/RelayMessenger.Server.Services/appsettings.Production.json in the clone (git-ignored), as the
# relay's do; dotnet publish copies it into every release. A blank VAPID private key is generated into that file in the
# clone before the build, so there is nothing to copy back. Without the file, a template is written to edit. It holds the
# admin keys (Access:AdminKeys), the allowed web origins (Services:AllowedOrigins; empty refuses every browser), the relay
# address: its port for Relay Services alone (Services:RelayUrl, ws://...:5002/msh). There is no password for it: Relay Services proves a key
# pair, kept in STATE_DIR/relay.key, and the relay has the public half (RelayServices:PublicKey).
# Store:Url and Store:Key are the store's (release-store.sh). Without a store there is no history: leave the section out.
#
# BACK THAT FILE UP: it holds the VAPID private key, and a new key voids every subscription.
#
# The state (relay.key, approvals.json, subscriptions.json) is kept in STATE_DIR, outside the releases.
#
# The service listens on http://localhost:5100 (Kestrel:Endpoints:Web:Url); browsers need it over HTTPS, so put a tunnel
# or reverse proxy in front, without client-certificate requests (they break SignalR as they broke wss on the relay).
set -euo pipefail

NAME=release-services
WHAT="Relay Services"
PROJECT=RelayMessenger.Server.Services
DESCRIPTION="RelayMessenger Relay Services (approvals, history, Web Push)"
RUN_AS="${RUN_AS:-relaymessenger-services}"   # the account it runs as: a dedicated service account (created), or e.g. RUN_AS=$USER
SERVICE="${SERVICE:-relaymessenger-services}"
APP_DIR="${APP_DIR:-/var/www/RelayMessengerServices}"
STATE_DIR="${STATE_DIR:-/var/lib/relaymessenger-services}" # relay.key, approvals.json, subscriptions.json, outside the releases so they survive them
UNIT_EXTRA="Environment=Services__StateDirectory=$STATE_DIR
UMask=0077
ReadWritePaths=$STATE_DIR"

# The state folder is the service's own: no one else (but root) gets in.
install_more() { sudo install -d -m 700 -o "$RUN_AS" -g "$1" "$STATE_DIR"; }

# publish copies every .json in the project: a clone's local state files do not belong in a release.
clean_output() { rm -f "$1"/subscriptions.json* "$1"/approvals.json* "$1"/relay.key*; }

# ---- settings: the clone's appsettings.Production.json ----
check_settings() {
  command -v python3 > /dev/null || die "python3 is needed"
  if [ ! -f "$SETTINGS" ]; then
    (umask 077; cat > "$SETTINGS" <<'EOF'
{
  "Services": {
    "RelayUrl": "ws://relay.example.com:5002/msh",
    "AllowedOrigins": [ "https://app.example.com" ]
  },
  "Access": { "AdminKeys": [ "ADMIN-PUBLIC-KEY-BASE64.example.com" ] },
  "Store": { "Url": "http://store.example.com:5200", "Key": "CHANGE-ME.example.com" },
  "Push": {
    "Enabled": true,
    "VapidSubject": "mailto:you@example.com",
    "Vapid": { "PrivateKey": "" }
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
before_build() {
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

# ---- --key: the public key for the relay's settings ----
# The private key in the settings, when there is one: the service takes it before relay.key (RelayKey.cs), and an environment variable before the
# settings file. .NET reads the names without regard to case.
key_in_settings() {
  local from_env
  from_env="$(sudo cat "/etc/$SERVICE.env" 2> /dev/null | sed -nE 's/^[[:space:]]*services__privatekey=[[:space:]]*(.*)$/\1/Ip' | tail -1 | tr -d "\"' \t\r")" || true
  if [ -n "$from_env" ]; then echo "$from_env"; return; fi
  [ -f "$SETTINGS" ] || return 0
  python3 -I - "$SETTINGS" <<'EOF' || die "$SETTINGS cannot be read"
import json, sys
with open(sys.argv[1], encoding="utf-8-sig") as f:
    node = json.load(f)
for name in ("services", "privatekey"):
    node = next((v for k, v in node.items() if k.lower() == name), None) if isinstance(node, dict) else None
print((node or "").strip())
EOF
}

# The public half of a private key (32 bytes of X25519, base64) on standard input: never an argument, which any user of the server can see.
public_half() {
  { printf '\x30\x2e\x02\x01\x00\x30\x05\x06\x03\x2b\x65\x6e\x04\x22\x04\x20'; base64 -d; } 2> /dev/null | openssl pkey -inform DER -pubout -outform DER 2> /dev/null | tail -c 32 | base64
}

# Prints the public half of the key the service logs in with. The service makes the pair itself at its first start; this makes it before that,
# with the account that owns it, so that the relay can have the public half first. It is the same file in the same form (RelayKey.cs).
print_key() {
  local file="$STATE_DIR/relay.key" group given public
  command -v openssl > /dev/null || die "openssl is needed"
  command -v python3 > /dev/null || die "python3 is needed"
  given="$(key_in_settings)"
  if [ -n "$given" ]; then
    say "the settings have a private key (Services:PrivateKey), which goes before $file"
    public="$(echo "$given" | public_half)" || die "Services:PrivateKey is not a base64 X25519 private key (32 bytes)"
  else
    ensure_account
    group="$(id -gn "$RUN_AS")"
    install_more "$group"
    if ! sudo test -s "$file"; then
      openssl genpkey -algorithm X25519 -outform DER | tail -c 32 | base64 | sudo install -m 600 -o "$RUN_AS" -g "$group" /dev/stdin "$file"
      say "made a key pair ($file)"
    fi
    public="$(sudo cat "$file" | public_half)" || die "$file is not a base64 X25519 private key (32 bytes)"
  fi
  echo "The relay needs this public key (RelayServices:PublicKey):"
  echo "$public"
}

# shellcheck source=release-server.sh
. "$(dirname "$(readlink -f "$0")")/release-server.sh"
if [ "${1:-}" = --key ]; then print_key; else release_main "$@"; fi
