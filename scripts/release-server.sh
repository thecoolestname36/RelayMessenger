# Sourced by release-relaybroker.sh, release-services.sh and release-store.sh: everything a server release does the same way.
#
# The script that sources this sets NAME (its own, for messages), WHAT ("the relay"), PROJECT (its folder in src/), DESCRIPTION, the defaults of
# RUN_AS, SERVICE and APP_DIR, and calls `release_main "$@"`. It may also set UNIT_EXTRA (more lines for [Service]) and
# SWITCH_NOTE (said in the questions), and define check_settings, install_more, before_build and clean_output.
#
# Releases are folders, APP_DIR/releases/<UTC time>/, and APP_DIR/current points at the live one, so going back is a switch.

REPO="${REPO:-$HOME/git/thecoolestname36/RelayMessenger}"
UNIT_FILE="${UNIT_FILE:-/etc/systemd/system/$SERVICE.service}"
KEEP="${KEEP:-5}"                      # releases kept (the live one always is)
START_TIMEOUT="${START_TIMEOUT:-30}"   # seconds a release gets to start

ME="$(id -un)"
RELEASES="$APP_DIR/releases"
CURRENT="$APP_DIR/current"
SETTINGS="$REPO/src/$PROJECT/appsettings.Production.json"
die() { echo "$NAME: $*" >&2; exit 1; }
say() { echo "$NAME: $*"; }

# shellcheck source=release-tag.sh
. "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/release-tag.sh"

# What a script may add; nothing by default.
declare -F check_settings > /dev/null || check_settings() {
  [ -f "$SETTINGS" ] || die "$SETTINGS is missing ($WHAT's production settings: see README.MD)"
  ! command -v python3 > /dev/null || python3 -I -c 'import json,sys; json.load(open(sys.argv[1], encoding="utf-8-sig"))' "$SETTINGS" 2> /dev/null \
    || die "$SETTINGS is not valid JSON (no comments)"
}
declare -F install_more > /dev/null || install_more() { :; }   # gets the group
declare -F before_build > /dev/null || before_build() { :; }
declare -F clean_output > /dev/null || clean_output() { :; }   # gets the release folder

# ---- first run: account, folders, systemd unit ----
ensure_account() {
  if ! id "$RUN_AS" > /dev/null 2>&1; then
    sudo useradd --system --no-create-home --shell /usr/sbin/nologin "$RUN_AS"
    say "created the service account $RUN_AS"
  fi
}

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

  ensure_account
  local group; group="$(id -gn "$RUN_AS")"
  # Releases belong to you and are readable by the service's group only; setgid (2750) gives new releases that group.
  sudo install -d -m 2750 -o "$ME" -g "$group" "$APP_DIR" "$RELEASES"
  install_more "$group"

  sudo tee "$UNIT_FILE" > /dev/null <<UNIT
[Unit]
Description=$DESCRIPTION
After=network-online.target
Wants=network-online.target

[Service]
User=$RUN_AS
Group=$group
WorkingDirectory=$CURRENT
ExecStart=$dotnet $CURRENT/$PROJECT.dll
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
# Secrets may also live here instead of appsettings.Production.json (they win over it), e.g. Section__Name=...
# Create it with: sudo install -m 600 /dev/null /etc/$SERVICE.env
EnvironmentFile=-/etc/$SERVICE.env
Restart=always
RestartSec=5
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=$protect_home
PrivateTmp=true
${UNIT_EXTRA:-}

[Install]
WantedBy=multi-user.target
UNIT
  sudo systemctl daemon-reload
  sudo systemctl enable "$SERVICE" > /dev/null
  say "installed $UNIT_FILE"
}

# ---- releases ----
# Reads the journal, without sudo where the account may (group adm or systemd-journal): a release over SSH has a sudo rule for
# the restart alone, and anything more would stop at a password prompt with the new release already switched in.
journal() {
  if id -nG | grep -qwE 'adm|systemd-journal'; then journalctl --no-pager "$@"; else sudo journalctl --no-pager "$@"; fi
}

run_id() { systemctl show --property InvocationID --value "$SERVICE"; }

# Restarts, and waits until this very run says that it started: ASP.NET Core writes "Application started" once the settings are
# read, the ports are open and every hosted service runs. Then it has to stay up for a few seconds. A process that only exists
# proves nothing: with Restart=always a broken release exists again and again.
restart() {
  sudo systemctl restart "$SERVICE" || return 1
  local run waited=0
  run="$(run_id)"
  # grep -c, not -q: it reads to the end, so the pipe never fails (pipefail) for having found it early.
  until [ "$(journal --quiet _SYSTEMD_INVOCATION_ID="$run" 2> /dev/null | grep -c 'Application started')" -gt 0 ]; do
    [ "$waited" -lt "$START_TIMEOUT" ] && [ "$(run_id)" = "$run" ] && systemctl is-active --quiet "$SERVICE" || return 1
    sleep 1
    waited=$((waited + 1))
  done
  sleep 4
  [ "$(run_id)" = "$run" ] && systemctl is-active --quiet "$SERVICE"
}

switch_to() { ln -sfn "$1" "$CURRENT.tmp" && mv -T "$CURRENT.tmp" "$CURRENT"; }
releases() { ls -1d "$RELEASES"/*/ 2> /dev/null | sed 's:/$::' | sort; }
label_of() { echo "$(basename "$1") $(cat "$1/COMMIT" 2> /dev/null)"; }

# Nothing goes live without a yes (Enter = yes). Without a terminal nothing is switched.
confirm() {
  local answer
  [ -t 0 ] || { echo "$1: not a terminal, so nothing was switched (run it interactively)" >&2; return 1; }
  read -r -p "$1 [Y/n] " answer
  case "$answer" in ""|[Yy]|[Yy][Ee][Ss]) return 0 ;; *) return 1 ;; esac
}

# Switches to $1 and restarts; when it does not start, goes back to what was live before ($2, may be empty). False then.
go_live() {
  local to="$1" before="$2"
  switch_to "$to"
  restart && return 0
  echo "$NAME: $WHAT did not start on $(basename "$to"); last log lines:" >&2
  journal -u "$SERVICE" -n 30 >&2 || true
  [ -n "$before" ] && [ -d "$before" ] && [ "$before" != "$to" ] || return 1
  switch_to "$before"
  if restart; then echo "$NAME: back on $(basename "$before")" >&2
  else echo "$NAME: $(basename "$before") did not start either: sudo journalctl -u $SERVICE -n 50" >&2; fi
  return 1
}

list_releases() {
  local live r
  live="$(readlink -f "$CURRENT" 2> /dev/null || true)"
  for r in $(releases); do echo "$(label_of "$r")$([ "$r" != "$live" ] || echo "  (live)")"; done
}

roll_back() {
  local live prev
  live="$(readlink -f "$CURRENT")"
  prev="$(releases | awk -v live="$live" '$0 == live { print last; exit } { last = $0 }')"
  [ -n "$prev" ] || die "no release before $(basename "$live")"
  confirm "Roll back to $(label_of "$prev")?${SWITCH_NOTE:+ $SWITCH_NOTE}" || exit 1
  go_live "$prev" "$live" || exit 1
  say "rolled back to $(label_of "$prev")"
}

release() {
  local pull="$1" commit version folder live old
  [ -d "$REPO/.git" ] || die "no clone at $REPO (set REPO=...)"
  check_settings
  [ -f "$UNIT_FILE" ] || install_service
  [ "$pull" -eq 0 ] || checkout_release_tag "$REPO"
  commit="$(release_label "$REPO")"   # "release/v0.4 <short commit>": in COMMIT, --list and the prompt
  version="$(date -u +%Y%m%d%H%M%S)"
  folder="$RELEASES/$version"
  before_build
  say "building $commit into $folder"
  dotnet publish "$REPO/src/$PROJECT/$PROJECT.csproj" -c Release -o "$folder" --nologo -v q
  rm -f "$folder/appsettings.Development.json" "$folder/appsettings.Local.json"   # never used in production
  clean_output "$folder"
  [ -f "$folder/appsettings.Production.json" ] || die "the release has no appsettings.Production.json"
  echo "$commit" > "$folder/COMMIT"
  chmod -R u+rwX,g+rX,g-w,o-rwx "$folder"   # readable by the service's group, nobody else
  [ "$(stat -c %G "$folder")" = "$(id -gn "$RUN_AS")" ] || die "$folder is not in the group of $RUN_AS: is $RELEASES setgid (mode 2750)?"

  if ! confirm "Switch $WHAT to $version ($commit) and restart it?${SWITCH_NOTE:+ $SWITCH_NOTE}"; then
    rm -rf "$folder"
    echo "not switched; $version was removed" >&2
    exit 1
  fi
  if ! go_live "$folder" "$(readlink -e "$CURRENT" || true)"; then   # -e: empty at the first release, which has none to go back to
    [ "$(readlink -f "$CURRENT")" = "$folder" ] || rm -rf "$folder"   # the failed build is not kept (its log is in the journal)
    exit 1
  fi
  say "$version ($commit) is live"

  # Keep the newest KEEP releases (never the live one).
  live="$(readlink -f "$CURRENT")"
  releases | head -n -"$KEEP" | while read -r old; do [ "$old" = "$live" ] || rm -rf "$old"; done
}

release_main() {
  [ "$ME" != root ] || die "run it as yourself, not root (it uses sudo where needed)"
  case "${1:-}" in
    --list) list_releases ;;
    --rollback) roll_back ;;
    --no-pull) release 0 ;;
    "") release 1 ;;
    *) die "unknown option $1 (see the top of the script)" ;;
  esac
}
