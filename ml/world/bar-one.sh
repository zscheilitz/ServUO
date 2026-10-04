#!/usr/bin/env bash
# One duel bar of one policy on one arena lab: bar-one.sh <lab> <run name> <bar tag>
# The lab must already be an arena copy (prep-lab1-arena.sh + unify_labs.sh) and up.
set -u
i=$1; NAME=$2; tag=$3
TREE=/c/localdocs/ServUO-pub57
PY=$TREE/ml/.venv/Scripts/python.exe
HERE=$(cd "$(dirname "$0")" && pwd)
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_port() { [ "$1" = 1 ] && echo 2595 || echo "$((2610 + $1))"; }
d=$(lab_dir "$i"); port=$(lab_port "$i")
start=$(date +%s)
bash "$d/Scripts/Custom/Combat/lab.sh" say set fast max >/dev/null 2>&1
bash "$d/Scripts/Custom/Combat/lab.sh" say set concurrency 60 >/dev/null 2>&1
( cd "$TREE" && "$PY" -u ml/evaluate.py --model "ml/runs/$NAME/model" --steps 720000 --num-envs 60 --port "$port" ) > "$HERE/bar-$NAME-$tag-lab$i.out" 2>&1 &
e=$!
sleep 8
bash "$d/Scripts/Custom/Combat/lab.sh" say batch "Config/CombatLab${tag}EvalAll.txt" >/dev/null 2>&1
wait $e
bash "$d/Scripts/Custom/Combat/lab.sh" say abort >/dev/null 2>&1
f=$(ls -t "$d"/Logs/CombatLab/*-CombatLab${tag}EvalAll-summary.csv 2>/dev/null | head -1)
if [ -n "$f" ] && [ "$(stat -c %Y "$f")" -ge "$start" ]; then
    awk -F, -v t="$NAME/$tag" 'NR>1 {w+=$9; l+=$10; x+=$11} END {printf "%-26s %5d W %5d L %5d T\n", t, w, l, x}' "$f"
    awk -F, 'NR>1{printf "    %-28s W %3d L %3d T %3d\n", $4, $9, $10, $11}' "$f"
else
    printf '%-26s no summary\n' "$NAME/$tag"
fi
