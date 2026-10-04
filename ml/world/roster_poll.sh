#!/usr/bin/env bash
# Poll the live shard's fight rosters every 2 s for N polls; one line per body per poll.
N=${1:-90}
OUT=${2:-roster-poll.txt}
: > "$OUT"
for i in $(seq 1 $N); do
    bash /c/localdocs/ServUO-pub57/ml/world/world.sh -d /c/localdocs/ServUO-pub57 say fights 2>/dev/null | grep '^    \[' | sed "s/^/$i\t/" >> "$OUT"
    sleep 2
done
echo "polls $N, lines $(wc -l < "$OUT")"
