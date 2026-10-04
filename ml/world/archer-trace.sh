#!/usr/bin/env bash
#
# A trace of each net on the archer shapes, and the three numbers the field
# complained of (ml/world/archer_check.py). One lab per arm, same round.
#
#   archer-trace.sh NAME [NAME...]
set -u
cd "$(dirname "$0")"
TREE=/c/localdocs/ServUO-pub57
PY=$TREE/ml/.venv/Scripts/python.exe
SECONDS_EACH=${SECONDS_EACH:-420}
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_port() { [ "$1" = 1 ] && echo 2595 || echo "$((2610 + $1))"; }

arm() {
    local i=$1 name=$2 d port
    d=$(lab_dir "$i"); port=$(lab_port "$i")
    bash "$d/Scripts/Custom/Combat/lab.sh" say set fast max >/dev/null 2>&1
    bash "$d/Scripts/Custom/Combat/lab.sh" say set concurrency 40 >/dev/null 2>&1
    local out
    out=$(cygpath -w "$PWD/trace-$name.npz")
    ( cd "$TREE" && "$PY" -u ml/trace.py --model "ml/runs/$name/model" --out "$out" \
        --num-envs 40 --port "$port" --seconds "$SECONDS_EACH" ) > "trace-$name.out" 2>&1 &
    local t=$!
    sleep 6
    bash "$d/Scripts/Custom/Combat/lab.sh" say batch Config/CombatLabSkirmish.txt 2>&1 | tail -1 | sed "s/^/$name: /"
    wait $t
    bash "$d/Scripts/Custom/Combat/lab.sh" say abort >/dev/null 2>&1
    tail -1 "trace-$name.out"
}

i=-1
pids=""
for name in "$@"; do
    i=$((i + 2))
    arm "$i" "$name" &
    pids="$pids $!"
done
for p in $pids; do wait "$p"; done
