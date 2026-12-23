#!/usr/bin/env bash
# release-relay.sh: installs (on its first run) and releases the RelayMessenger relay on this server.
# A personal utility, run it as yourself (it asks for sudo where it needs it):
#
#   scripts/release-relay.sh              # the newest release/v* tag on main (release-tag.sh), build, ask (Y/n), switch, restart; back to the last one if the relay does not start
#   scripts/release-relay.sh --no-pull    # build what is checked out now, tag or not
#   scripts/release-relay.sh --rollback   # switch back to the previous release
#   scripts/release-relay.sh --list       # show the releases
#
# First run also: creates the service account (unless RUN_AS is you), the folders and the systemd unit. The relay keeps no
# state (what an admin approved lives in Relay Services: release-services.sh).
#
# The relay's settings come from RelayMessenger.Server.Relay/appsettings.Production.json in the clone (git-ignored);
# dotnet publish copies it into every release. It holds the device login and, for Relay Services, a port for
# them alone (Kestrel:Endpoints:Services:Url) and their public key (RelayServices:PublicKey; scripts/release-services.sh --key prints it on their
# server). With those set, no web app broadcasts while Relay Services is not connected; radios always pass. Let the firewall take that port from
# the Relay Services server only.
set -euo pipefail

NAME=release-relay
WHAT="the relay"
PROJECT=RelayMessenger.Server.Relay
DESCRIPTION="RelayMessenger relay (MQTT broker for Meshtastic radios and web clients)"
RUN_AS="${RUN_AS:-relaymessenger}"   # the account it runs as: a dedicated service account (created), or e.g. RUN_AS=$USER
SERVICE="${SERVICE:-relaymessenger}"
APP_DIR="${APP_DIR:-/var/www/RelayMessenger}"

# shellcheck source=release-server.sh
. "$(dirname "$(readlink -f "$0")")/release-server.sh"
release_main "$@"
