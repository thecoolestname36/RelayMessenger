# Sourced by release-server.sh (release-relaybroker.sh, release-services.sh, release-store.sh): what a server release builds.
#
# A server releases tags, never a branch: the newest release tag (release/v*) on GitHub's main, checked out detached. The clone keeps
# no branch of its own, so a main that was rewritten can never block a release (pull --ff-only did), and what is live is
# always a tag anyone can read. A tag never moves once released: git refuses to overwrite a tag the clone already has, and
# the release stops there. To release an older tag, use --rollback (it switches to an earlier build on this server).

# Checks out the newest release/v* tag on origin/main in the clone at $1. Stops (die) on a fetch that fails, a tag that moved, no tag,
# or local changes to tracked files (git-ignored settings are never touched).
checkout_release_tag() {
  local repo="$1" tag out
  git -C "$repo" fetch --quiet origin main || die "could not fetch main from GitHub"
  if ! out="$(git -C "$repo" fetch --tags origin 2>&1)"; then
    echo "$out" >&2
    die "fetching the tags failed (a released tag that moved on GitHub is refused: tags never move)"
  fi
  tag="$(git -C "$repo" tag --list 'release/v*' --merged origin/main --sort=-v:refname | head -n 1)"
  [ -n "$tag" ] || die "no release/v* tag on main: tag the release first (git tag release/vX.Y && git push origin release/vX.Y)"
  [ -z "$(git -C "$repo" status --porcelain --untracked-files=no)" ] \
    || die "the clone at $repo has local changes to tracked files: git -C $repo status (settings files are git-ignored and are kept)"
  git -C "$repo" -c advice.detachedHead=false checkout --quiet --detach "$tag" || die "could not check out $tag"
  say "checked out $tag ($(git -C "$repo" rev-parse --short HEAD))"
}

# What a release is called in its COMMIT file, --list and the prompt: "release/v0.4 <short commit>", or the commit alone when HEAD is no tag
# (--no-pull on something else).
release_label() {
  local repo="$1" tag commit
  commit="$(git -C "$repo" rev-parse --short HEAD)"
  tag="$(git -C "$repo" describe --tags --exact-match --match 'release/v*' HEAD 2> /dev/null || true)"
  echo "${tag:+$tag }$commit"
}
