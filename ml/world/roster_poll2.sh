#!/usr/bin/env bash
# Poll a shard's fight rosters: roster_poll2.sh <shard dir> <polls> <out>
DIR=$1; N=${2:-200}; OUT=$3
: > "$OUT"
for i in $(seq 1 $N); do
    bash /c/localdocs/ServUO-pub57/ml/world/world.sh -d "$DIR" say fights 2>/dev/null | grep '^    \[' | sed "s/^/$i\t/" >> "$OUT"
    sleep 2
done
echo "polls $N, lines $(wc -l < "$OUT")"
