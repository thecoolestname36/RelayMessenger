#!/usr/bin/env bash
# release-store.sh: installs (on its first run) and releases the RelayMessenger store (RelayMessenger.Server.Store) on this
# server. A personal utility, like release-relaybroker.sh. Run it as yourself (it asks for sudo where it needs it):
#
#   scripts/release-store.sh              # the newest release/v* tag on main (release-tag.sh), build, ask (Y/n), switch, restart; back to the last one if the store does not start
#   scripts/release-store.sh --no-pull    # build what is checked out now, tag or not
#   scripts/release-store.sh --rollback   # switch back to the previous release
#   scripts/release-store.sh --list       # show the releases
#
# EVERY RESTART EMPTIES THE STORE (it keeps everything in memory), so release it only when the store itself changed, not
# with every release of Relay Services.
#
# First run also: creates the service account (unless RUN_AS is you), the folders and the systemd unit.
#
# The settings come from src/RelayMessenger.Server.Store/appsettings.Production.json in the clone (git-ignored); dotnet publish
# copies it into every release. It holds the address to listen on (Kestrel:Endpoints:Store:Url, the LAN address) and
# Store:Key, the same secret as in the settings of Relay Services.
set -euo pipefail

NAME=release-store
WHAT="the store"
PROJECT=RelayMessenger.Server.Store
DESCRIPTION="RelayMessenger store (what Relay Services keeps in memory across its restarts)"
SWITCH_NOTE="This empties the store."
RUN_AS="${RUN_AS:-relaymessenger-store}"   # the account it runs as: a dedicated service account (created), or e.g. RUN_AS=$USER
SERVICE="${SERVICE:-relaymessenger-store}"
APP_DIR="${APP_DIR:-/var/www/RelayMessengerStore}"

# shellcheck source=release-server.sh
. "$(dirname "$(readlink -f "$0")")/release-server.sh"
release_main "$@"
