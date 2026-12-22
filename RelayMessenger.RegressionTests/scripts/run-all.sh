#!/usr/bin/env bash
# The full regression run: every browser script, in groups side by side. Each group has its own relay, Services, fake push service, radio port, Chromium and
# run folder (run/g1, run/g2, ...), all share one build and one client host. A group starts with 01-03 (they make the admin and
# send the radio traffic later scripts build on), then runs its scripts in order. 26 and 27 measure time, so they run
# alone, after the rest. Prints a summary; run/results.log has every check.
# Options: --serial (one stack, every script in name order), --keep (leave the first stack running afterwards),
# --no-start (as --serial, on a stack you already started).
set -uo pipefail
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
RUN="$PROJECT/run"
KEEP=0; START=1; SERIAL=0
for a in "$@"; do case "$a" in --keep) KEEP=1;; --no-start) START=0; SERIAL=1;; --serial) SERIAL=1;; esac; done

SETUP="01 02 03"
# Balanced by time; a script stays after those it builds on (04 after 03). New scripts not named here join the first group.
GROUPS_OF=(
  "04 05 06 07 08 09 10 20 23 28 29 41"
  "12 16 38 40 44 45"
  "21 31 32 36 37 39 42"
  "22 30 33 34 43 46 49 51"
  "11 13 14 15 17 18 19 24 25 35 52"
)
ALONE="26 27"

# Every script runs somewhere, whatever the lists above say.
named=" $SETUP ${GROUPS_OF[*]} $ALONE "
for f in "$PROJECT"/browser/[0-9][0-9]-*.mjs; do n="$(basename "$f" | cut -c1-2)"; [[ "$named" == *" $n "* ]] || GROUPS_OF[0]+=" $n"; done

T0=$SECONDS
mkdir -p "$RUN"; rm -f "$RUN/results.log"

# stack <group number>: the environment of its relay, Services, fake push service, radio and browser (group 1 has the usual ports).
stack() {
  local i=$(($1 - 1))
  export RELAY_PORT=$((5000 + 10 * i)) RADIO_PORT=$((1883 + 10 * i)) CDP_PORT=$((9333 + 10 * i))
  export SERVICES_PORT=$((5100 + 10 * i)) FAKEPUSH_PORT=$((5199 + 10 * i))
  export RADIO_HOST="127.0.0.1:$RADIO_PORT" RELAY_WS="ws://127.0.0.1:$RELAY_PORT/msh" REG_RUN="$RUN/g$1"
  if [ "$1" -gt 1 ]; then export NO_BUILD=1 NO_CLIENT=1; fi
}
# scripts <number>...: runs them in the current environment, results in $REG_RUN/results.log.
scripts() {
  local log="${REG_RUN:-$RUN}/results.log"
  for n in "$@"; do
    for script in "$PROJECT/browser/$n"-*.mjs; do
      local t=$SECONDS before after rc
      before=$(grep -c '^FAIL' "$log" 2>/dev/null || true)
      node "$script"; rc=$?
      after=$(grep -c '^FAIL' "$log" 2>/dev/null || true)
      # A script that stops without a failed check (a crash, a missing import) must not look like a pass.
      if [ "$rc" -ne 0 ] && [ "${after:-0}" -eq "${before:-0}" ]; then echo "FAIL  $(basename "$script") stopped with exit code $rc" | tee -a "$log"; fi
      echo "== $(basename "$script"): $((SECONDS - t)) s"
    done
  done
}
# The setup scripts count once; in the other groups only their failures do.
group() {
  local g=$1; shift
  stack "$g"; rm -f "$REG_RUN/results.log"
  scripts $SETUP
  [ "$g" -eq 1 ] || { grep '^FAIL' "$REG_RUN/results.log" > "$REG_RUN/setup.log"; mv "$REG_RUN/setup.log" "$REG_RUN/results.log"; }
  scripts "$@"
}
stop_all() { for g in $(seq 1 ${#GROUPS_OF[@]}); do (stack "$g"; "$PROJECT/scripts/stop-stack.sh" > /dev/null); done; }

if [ "$SERIAL" -eq 1 ]; then
  [ "$START" -eq 0 ] || "$PROJECT/scripts/start-stack.sh" || exit 1
  rm -f "$RUN/results.log"
  scripts $(for f in "$PROJECT"/browser/[0-9][0-9]-*.mjs; do basename "$f" | cut -c1-2; done)
  [ "$KEEP" -eq 1 ] || "$PROJECT/scripts/stop-stack.sh"
else
  trap 'kill $(jobs -p) 2>/dev/null; stop_all; exit 130' INT TERM
  for g in $(seq 1 ${#GROUPS_OF[@]}); do
    (stack "$g"; "$PROJECT/scripts/start-stack.sh") || { stop_all; exit 1; }
  done
  for g in $(seq 1 ${#GROUPS_OF[@]}); do
    group "$g" ${GROUPS_OF[$((g - 1))]} 2>&1 | sed -u "s/^/[$g] /" &
  done
  wait
  for g in $(seq 2 ${#GROUPS_OF[@]}); do (stack "$g"; "$PROJECT/scripts/stop-stack.sh" > /dev/null); done
  (stack 1; scripts $ALONE)
  cat "$RUN"/g*/results.log > "$RUN/results.log"
  [ "$KEEP" -eq 1 ] || stop_all
fi
pass=$(grep -c '^PASS' "$RUN/results.log" || true); fail=$(grep -c '^FAIL' "$RUN/results.log" || true)
grep '^FAIL' "$RUN/results.log"
echo "== $pass passed, $fail failed in $(((SECONDS - T0) / 60)) min (run/results.log)"
[ "$fail" -eq 0 ]
