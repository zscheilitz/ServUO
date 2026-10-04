#!/usr/bin/env bash
# Four representative duel bars for one net, one wave of the fleet: enough
# to place a checkpoint against the others without an hour of lab time.
# Mage and Halberd are the two the world diet cost most, OpenAll is the
# broadest body and OpenDumpStr the one that collapsed under t-world-c.
#
#   bars-four.sh NAME
set -u
cd "$(dirname "$0")"
NAME=${1:?name}
TREE=/c/localdocs/ServUO-pub57
PY=$TREE/ml/.venv/Scripts/python.exe
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_port() { [ "$1" = 1 ] && echo 2595 || echo "$((2610 + $1))"; }

one() {
    local i=$1 tag=$2 d port start f
    d=$(lab_dir "$i"); port=$(lab_port "$i")
    start=$(date +%s)
    bash "$d/Scripts/Custom/Combat/lab.sh" say set fast max >/dev/null 2>&1
    bash "$d/Scripts/Custom/Combat/lab.sh" say set concurrency 60 >/dev/null 2>&1
    ( cd "$TREE" && "$PY" -u ml/evaluate.py --model "ml/runs/$NAME/model" --steps 720000 --num-envs 60 --port "$port" ) > "four-$NAME-$tag.out" 2>&1 &
    local e=$!
    sleep 8
    bash "$d/Scripts/Custom/Combat/lab.sh" say batch "Config/CombatLab${tag}EvalAll.txt" >/dev/null 2>&1
    wait $e
    bash "$d/Scripts/Custom/Combat/lab.sh" say abort >/dev/null 2>&1
    f=$(ls -t "$d"/Logs/CombatLab/*-summary.csv 2>/dev/null | head -1)
    if [ -n "$f" ] && [ "$(date -r "$f" +%s)" -ge "$start" ]; then
        awk -F, -v t="$tag" 'NR>1 {w+=$9; l+=$10; x+=$11} END {printf "%-14s %5d W %5d L %5d T\n", t, w, l, x}' "$f"
    else
        printf '%-14s no summary\n' "$tag"
    fi
}

i=${LAB0:-0}
pids=""
for tag in Mage Halberd OpenAll OpenDumpStr; do
    i=$((i + 1))
    one "$i" "$tag" &
    pids="$pids $!"
done
for p in $pids; do wait "$p"; done
