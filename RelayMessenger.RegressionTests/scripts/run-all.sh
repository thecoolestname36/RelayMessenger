#!/usr/bin/env bash
# The full regression run: every browser script, in groups side by side. Each group has its own relay, Services, fake push service, radio port, Chromium and
# run folder (run/g1, run/g2, ...), all share one build and one client host. A group starts with 01-03 (they make the admin and
# send the radio traffic later scripts build on), then runs its scripts in order. 26 and 27 measure time, so they run
# alone, after the rest. A script whose name holds "-registered" (NN-registered-....mjs) needs a relay with Relay Services registered
# (start-stack.sh --registered): those form a group of their own on such a stack. Prints a summary; run/results.log has every check.
# Options: --serial (one stack at a time, every script in name order: the registered ones last, on a second stack), --keep (leave the
# first stack, or with --serial the last one, running afterwards; a kept registered stack is stopped with REG_RUN=<project>/run/registered), --no-start (on
# a stack you already started, the scripts of its kind).
set -uo pipefail
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
RUN="$PROJECT/run"
KEEP=0; START=1; SERIAL=0
for a in "$@"; do case "$a" in --keep) KEEP=1;; --no-start) START=0; SERIAL=1;; --serial) SERIAL=1;; esac; done

SETUP="01 02 03"
# Balanced by time; a script stays after those it builds on (04 after 03). New scripts not named here join the first group.
GROUPS_OF=(
  "04 05 06 07 08 09 10 20 23 28 29 41 50"
  "12 32 38 40 44"
  "21 31 36 37 39 42"
  "22 30 33 34 43 46 51 53 58"
  "11 13 14 15 18 19 24 25 35 52 57"
  "16 17 45 47 48 49 59"
)
ALONE="26 27"

# Every script runs somewhere, whatever the lists above say.
named=" $SETUP ${GROUPS_OF[*]} $ALONE "
PLAIN=""; REGISTERED=""
for f in "$PROJECT"/browser/[0-9][0-9]-*.mjs; do
  n="$(basename "$f" | cut -c1-2)"
  if [[ "$f" == *-registered* ]]; then REGISTERED+=" $n"; continue; fi
  PLAIN+=" $n"
  [[ "$named" == *" $n "* ]] || GROUPS_OF[0]+=" $n"
done
# The registered scripts are one more group, on the one stack of that kind.
REGISTERED_GROUP=0
if [ -n "$REGISTERED" ]; then GROUPS_OF+=("$REGISTERED"); REGISTERED_GROUP=${#GROUPS_OF[@]}; fi

T0=$SECONDS
mkdir -p "$RUN"; rm -f "$RUN/results.log"

# stack <group number>: the environment of its relay, Services, fake push service, radio and browser (group 1 has the usual ports).
stack() {
  local i=$(($1 - 1))
  [ "$i" -lt 6 ] || i=$((i + 1)) # not 5060: browsers refuse that port (SIP)
  export RELAY_PORT=$((5000 + 10 * i)) RADIO_PORT=$((1883 + 10 * i)) CDP_PORT=$((9333 + 10 * i))
  export SERVICES_PORT=$((5100 + 10 * i)) STORE_PORT=$((5200 + 10 * i)) FAKEPUSH_PORT=$((5199 + 10 * i))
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
# start <group number>: its stack, of the group's kind (in its environment, stack() first).
start() { "$PROJECT/scripts/start-stack.sh" $([ "$1" -ne "$REGISTERED_GROUP" ] || echo --registered); }
# On a registered stack nothing of a web app passes on msh/ unless an admin approved it, and the setup scripts write in LongFast: it is
# approved first, with the tool and the run's admin key, once Relay Services answer.
approve_longfast() {
  local tool="$PROJECT/bin/Debug/net10.0/RelayMessenger.RegressionTests.dll"
  for _ in $(seq 1 60); do
    dotnet "$tool" webask broadcast channel:LongFast:AQ== --number 0 --keyfile "${REG_RUN:-$RUN}/admin.key" > /dev/null 2>&1 && return 0
    sleep 1
  done
  echo "FAIL  run-all.sh could not approve Broadcast for LongFast on the registered stack" | tee -a "${REG_RUN:-$RUN}/results.log"
  return 1
}
# The setup scripts count once; in the other groups only their failures do.
group() {
  local g=$1; shift
  rm -f "$REG_RUN/results.log"
  [ "$g" -ne "$REGISTERED_GROUP" ] || approve_longfast
  scripts $SETUP
  [ "$g" -eq 1 ] || { grep '^FAIL' "$REG_RUN/results.log" > "$REG_RUN/setup.log"; mv "$REG_RUN/setup.log" "$REG_RUN/results.log"; }
  scripts "$@"
}
stop_all() { for g in $(seq 1 ${#GROUPS_OF[@]}); do (stack "$g"; "$PROJECT/scripts/stop-stack.sh" > /dev/null); done; }

if [ "$SERIAL" -eq 1 ] && [ "$START" -eq 0 ]; then
  rm -f "$RUN/results.log"
  if [ -f "${REG_RUN:-$RUN}/asks-for-approval" ]; then scripts $REGISTERED; else scripts $PLAIN; fi
elif [ "$SERIAL" -eq 1 ]; then
  "$PROJECT/scripts/start-stack.sh" || exit 1
  rm -f "$RUN/results.log"
  scripts $PLAIN
  if [ -n "$REGISTERED" ]; then
    "$PROJECT/scripts/stop-stack.sh" > /dev/null
    # A run folder of its own (starting a stack empties the logs of its folder), on the usual ports.
    export REG_RUN="$RUN/registered"
    "$PROJECT/scripts/start-stack.sh" --registered || exit 1
    group "$REGISTERED_GROUP" $REGISTERED
    cat "$REG_RUN/results.log" >> "$RUN/results.log"
  fi
  [ "$KEEP" -eq 1 ] || "$PROJECT/scripts/stop-stack.sh"
else
  trap 'kill $(jobs -p) 2>/dev/null; stop_all; exit 130' INT TERM
  for g in $(seq 1 ${#GROUPS_OF[@]}); do
    (stack "$g"; start "$g") || { stop_all; exit 1; }
  done
  for g in $(seq 1 ${#GROUPS_OF[@]}); do
    (stack "$g"; group "$g" ${GROUPS_OF[$((g - 1))]}) 2>&1 | sed -u "s/^/[$g] /" &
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
