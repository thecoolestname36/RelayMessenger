#!/usr/bin/env bash
# Stops what start-stack.sh started (by the process groups it recorded), and waits until they have exited, so
# start-stack.sh can run straight after (Chromium takes a moment to release its port).
PROJECT="$(cd "$(dirname "$0")/.." && pwd)"
RUN="${REG_RUN:-$PROJECT/run}"
groups=()
for name in chrome client fakepush services store relay; do
  f="$RUN/$name.pid"
  if [ -f "$f" ]; then
    pg="$(cat "$f")"; groups+=("$pg")
    kill -- -"$pg" 2>/dev/null
    rm -f "$f"
  fi
done
for _ in $(seq 1 50); do
  alive=0
  for pg in "${groups[@]}"; do kill -0 -- -"$pg" 2>/dev/null && alive=1; done
  [ "$alive" = 0 ] && break
  sleep 0.2
done
for pg in "${groups[@]}"; do kill -9 -- -"$pg" 2>/dev/null; done
echo "Stack stopped."
