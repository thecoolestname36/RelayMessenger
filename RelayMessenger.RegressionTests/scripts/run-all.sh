#!/usr/bin/env bash
# The full regression run: starts a fresh stack, runs every browser script in order (each builds on the one before:
# 01 makes the admin, 03 sends the radio traffic 04 reloads), stops the stack and prints a summary.
# Options: --keep (leave the stack running afterwards), --no-start (use a stack you already started).
set -uo pipefail
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
KEEP=0; START=1
for a in "$@"; do case "$a" in --keep) KEEP=1;; --no-start) START=0;; esac; done
[ "$START" -eq 1 ] && { "$PROJECT/scripts/start-stack.sh" || exit 1; }
rm -f "$PROJECT/run/results.log"
for script in "$PROJECT"/browser/[0-9][0-9]-*.mjs; do
  echo "== $(basename "$script")"
  before=$(grep -c '^FAIL' "$PROJECT/run/results.log" 2>/dev/null || true)
  node "$script"; rc=$?
  after=$(grep -c '^FAIL' "$PROJECT/run/results.log" 2>/dev/null || true)
  # A script that stops without a failed check (a crash, a missing import) must not look like a pass.
  if [ "$rc" -ne 0 ] && [ "${after:-0}" -eq "${before:-0}" ]; then echo "FAIL  $(basename "$script") stopped with exit code $rc" | tee -a "$PROJECT/run/results.log"; fi
done
[ "$KEEP" -eq 1 ] || "$PROJECT/scripts/stop-stack.sh"
pass=$(grep -c '^PASS' "$PROJECT/run/results.log" || true); fail=$(grep -c '^FAIL' "$PROJECT/run/results.log" || true)
echo "== $pass passed, $fail failed (run/results.log)"
[ "$fail" -eq 0 ]
