#!/usr/bin/env bash
# Builds a Release of the web client into publish/client, checks it, and (after a confirm) uploads it to Cloudflare Pages.
#
#   scripts/release-client.sh                         build, check, deploy to the production branch (asks first)
#   scripts/release-client.sh --build-only            build and check only (upload publish/client/wwwroot by hand)
#   scripts/release-client.sh --deploy-only           deploy the existing publish/client (checks it again, no rebuild; it must
#                                                     have been built from the commit that is checked out now)
#   scripts/release-client.sh --branch preview        deploy as a preview (any branch other than the production one)
#   scripts/release-client.sh --yes                   do not ask before deploying
#   scripts/release-client.sh --allow-dirty           allow uncommitted changes in the working tree
#   scripts/release-client.sh --allow-untagged        deploy to production what is not a release/v* tag on main (a test build)
#
# Production (branch main) gets tags only, as the servers do (scripts/release-tag.sh): HEAD must be exactly a release/v* tag on
# GitHub's main, with nothing uncommitted.
#
# Deploying needs, in your shell profile (never in the repo):
#   CLOUDFLARE_API_TOKEN          an API token with only Account → Cloudflare Pages → Edit
#   CLOUDFLARE_ACCOUNT_ID         your Cloudflare account id
#   RELAYMESSENGER_PAGES_PROJECT  the Pages project name (or pass --project <name>). A name of our own: a general one could hold
#                                 another project's, and this would be uploaded over that site
# Wrangler runs through npx (pinned major version, cached after the first run): no global install.
set -euo pipefail

WRANGLER="wrangler@4"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="$ROOT/publish/client"
WWW="$OUT/wwwroot"
CLIENT="$ROOT/src/RelayMessenger.Client"
BUILT="$OUT/built-from" # beside wwwroot, so it is never uploaded: what the build was made from

build=1 deploy=1 yes=0 allow_dirty=0 allow_untagged=0
branch="main"
project="${RELAYMESSENGER_PAGES_PROJECT:-}"
while [ $# -gt 0 ]; do
  case "$1" in
    --build-only) deploy=0 ;;
    --deploy-only) build=0 ;;
    --branch) branch="${2:?--branch needs a name}"; shift ;;
    --project) project="${2:?--project needs a name}"; shift ;;
    --yes) yes=1 ;;
    --allow-dirty) allow_dirty=1 ;;
    --allow-untagged) allow_untagged=1 ;;
    -h|--help) sed -n '2,21p' "$0"; exit 0 ;;
    *) echo "Unknown option: $1 (see --help)" >&2; exit 2 ;;
  esac
  shift
done

fail() { echo "FAIL: $*" >&2; exit 1; }
cd "$ROOT"

# Git state: what is being released.
commit="$(git rev-parse --short HEAD)"
git_branch="$(git rev-parse --abbrev-ref HEAD)"
if [ -n "$(git status --porcelain)" ]; then
  [ "$allow_dirty" -eq 1 ] || fail "the working tree has uncommitted changes (commit them, or pass --allow-dirty)"
  dirty=1
else
  dirty=0
fi

# Production gets a tag on main only (as the servers, scripts/release-tag.sh), unless --allow-untagged.
tag="$(git describe --tags --exact-match --match 'release/v*' HEAD 2> /dev/null || true)"
if [ "$deploy" -eq 1 ] && [ "$branch" = main ] && [ "$allow_untagged" -ne 1 ]; then
  [ -n "$tag" ] || fail "HEAD ($commit) is not a release/v* tag: tag the release (or pass --allow-untagged for a test build)"
  [ "$dirty" -eq 0 ] || fail "a tagged release is built from the tag alone: commit or stash the changes"
  git fetch --quiet origin main || fail "could not fetch main from GitHub"
  git merge-base --is-ancestor HEAD origin/main || fail "$tag is not on GitHub's main: push it first (git push origin main $tag)"
fi

if [ "$build" -eq 1 ]; then
  # Deleting bin/obj under a running regression stack would break the run (it serves compiled Razor from bin).
  if ss -ltn 2>/dev/null | grep -q ':5001 '; then
    fail "something is listening on :5001 (the regression stack?). Stop it first: test/RelayMessenger.RegressionTests/scripts/stop-stack.sh"
  fi
  [ -f "$CLIENT/wwwroot/appsettings.Production.json" ] \
    || fail "src/RelayMessenger.Client/wwwroot/appsettings.Production.json is missing: the release would have no relay address"

  echo "== Clean"
  rm -rf "$OUT" "$CLIENT/bin" "$CLIENT/obj"

  echo "== Publish (Release)"
  dotnet publish "$CLIENT/RelayMessenger.Client.csproj" -c Release -o "$OUT" --nologo -v q

  echo "== Remove dev and local config (and their compressed copies)"
  rm -f "$WWW"/appsettings.Local.json* "$WWW"/appsettings.Development.json*

  printf '%s\n' "$(git rev-parse HEAD) dirty=$dirty" > "$BUILT"
else
  # Without this an old build would go out under the name of the tag that is checked out now.
  [ -f "$BUILT" ] || fail "no $BUILT: this build does not say what it was made from; build it again"
  built="$(cat "$BUILT")"
  [ "${built%% *}" = "$(git rev-parse HEAD)" ] || fail "publish/client was built from $(echo "$built" | cut -c1-7), but $commit is checked out: build again"
  if [ "${built#*dirty=}" != 0 ]; then
    [ "$allow_dirty" -eq 1 ] || fail "publish/client was built with uncommitted changes: build again (or pass --allow-dirty)"
    [ "$deploy" -eq 0 ] || [ "$branch" != main ] || [ "$allow_untagged" -eq 1 ] || fail "a tagged release is built from the tag alone: build again"
    dirty=1
  fi
fi

echo "== Check $WWW"
[ -f "$WWW/index.html" ] || fail "no $WWW/index.html (build first)"
stamp="$(grep -o '<meta name="relay-release" content="[0-9]\{14\}"' "$WWW/index.html" | grep -o '[0-9]\{14\}' || true)"
[ "$(printf '%s\n' "$stamp" | grep -c .)" -eq 1 ] || fail "expected one 14-digit release in index.html's relay-release meta, found: ${stamp:-none}"
others="$(grep -o '"r/[0-9]\{14\}/' "$WWW/index.html" | grep -v "\"r/$stamp/" | sort -u || true)"
[ -z "$others" ] || fail "index.html links another release's folder: $others"
own="$(grep -o "\"r/$stamp/[^\"]*\"" "$WWW/index.html" | tr -d '"' || true)"
[ -n "$own" ] || fail "index.html links nothing in r/$stamp/ (our own css/js)"
for f in $own; do [ -f "$WWW/$f" ] || fail "index.html links $f, which is not in the output"; done
[ -f "$WWW/r/$stamp/js/ui.js" ] || fail "r/$stamp/js/ui.js is missing (modules imported from .NET are found through it)"
[ -f "$WWW/404.html" ] || fail "404.html is missing (an unknown path would get index.html, cacheable as a runtime file)"
! grep -n '{build-version}\|#\[' "$WWW/index.html" || fail "index.html still has a placeholder"
! grep -q '<script type="importmap"></script>' "$WWW/index.html" || fail "index.html has an empty import map"
! ls "$WWW"/appsettings.Local.json* "$WWW"/appsettings.Development.json* >/dev/null 2>&1 || fail "dev or local config is in the output"
[ -f "$WWW/appsettings.Production.json" ] || fail "appsettings.Production.json is not in the output"
broker="$(grep -o '"BrokerUrl"[[:space:]]*:[[:space:]]*"[^"]*"' "$WWW/appsettings.Production.json" | sed 's/.*"\([^"]*\)"$/\1/')"
case "$broker" in wss://*) ;; *) fail "BrokerUrl in appsettings.Production.json must be wss://..., found: ${broker:-none}" ;; esac
[ -f "$WWW/_headers" ] || fail "_headers is missing (index.html and appsettings would be cached)"
grep -q "^  Content-Security-Policy: .*'sha256-" "$WWW/_headers" && ! grep -q '{script-hashes}' "$WWW/_headers" \
  || fail "_headers has no Content-Security-Policy with the hashes of index.html's scripts (build/CacheBusting.targets)"
grep -qx '/_framework/\*' "$WWW/_headers" || fail "_headers has no /_framework/* rule (every start would revalidate the runtime)"
grep -qx '/r/\*' "$WWW/_headers" || fail "_headers has no /r/* rule (every start would revalidate our own css/js)"

echo "   release  $stamp"
echo "   commit   ${tag:+$tag }$commit on $git_branch$([ "$dirty" -eq 1 ] && echo ' (with uncommitted changes)')"
echo "   relay    $broker"
echo "   folder   $WWW"

[ "$deploy" -eq 1 ] || { echo "Built and checked; not deployed (--build-only)."; exit 0; }

echo "== Deploy"
[ -n "$project" ] || fail "no Pages project: set RELAYMESSENGER_PAGES_PROJECT or pass --project <name>"
[ -n "${CLOUDFLARE_API_TOKEN:-}" ] || fail "CLOUDFLARE_API_TOKEN is not set"
[ -n "${CLOUDFLARE_ACCOUNT_ID:-}" ] || fail "CLOUDFLARE_ACCOUNT_ID is not set"
command -v npx >/dev/null || fail "npx not found (install Node.js 20 or later)"

if [ "$yes" -ne 1 ]; then
  read -r -p "Deploy release $stamp to Cloudflare Pages project '$project', branch '$branch'? [y/N] " answer
  case "$answer" in y|Y|yes) ;; *) echo "Not deployed."; exit 1 ;; esac
fi

npx --yes "$WRANGLER" pages deploy "$WWW" \
  --project-name "$project" \
  --branch "$branch" \
  --commit-hash "$(git rev-parse HEAD)" \
  --commit-message "Release $stamp (${tag:+$tag }$commit)" \
  --commit-dirty="$([ "$dirty" -eq 1 ] && echo true || echo false)"

echo "Deployed release $stamp."
