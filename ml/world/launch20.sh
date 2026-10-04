#!/usr/bin/env bash
# The protocol 20 launch on the no-greedy, directed-grid build: the fleet in
# the stage-A layout, the halberd control on lab1 (the incumbent must still
# win its duels on this build), the smoke on the world labs, then the chain.
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }
say "the fleet: three arena labs, five regions"
PREV=t-world-c NAME=t-world-20a ROSTER=c ARENA="1 2 3" REGIONS="4:britain 5:vesper 6:skara 7:minoc 8:yew" bash p20.sh prep 2>&1 | tail -24
say "the halberd control on lab1: the incumbent on this build"
d=/c/localdocs/ServUO-lab; start=$(date +%s)
bash $d/Scripts/Custom/Combat/lab.sh say set fast max >/dev/null 2>&1; bash $d/Scripts/Custom/Combat/lab.sh say set concurrency 60 >/dev/null 2>&1
( cd $R && ml/.venv/Scripts/python.exe -u ml/evaluate.py --model ml/runs/t-world-c/model --steps 240000 --num-envs 60 --port 2595 ) > "$HERE/ctl2-t-world-c.out" 2>&1 &
e=$!; sleep 8
bash $d/Scripts/Custom/Combat/lab.sh say batch Config/CombatLabHalberdEvalAll.txt >/dev/null 2>&1
wait $e
bash $d/Scripts/Custom/Combat/lab.sh say abort >/dev/null 2>&1
n=$(grep -oE "done: [0-9]+ episodes" "$HERE/ctl2-t-world-c.out" | grep -oE "[0-9]+")
tail -n "${n:-1000}" $d/Logs/CombatLab/rl-endings.csv | awk -F, '{c[$6]++; t++} END {for (k in c) printf "  %s %d (%.0f%%)\n", k, c[k], 100*c[k]/t}' | sort -k2 -rn
wins=$(tail -n "${n:-1000}" $d/Logs/CombatLab/rl-endings.csv | awk -F, '$6=="win"{w++} END{print 100*w/NR}')
echo "halberd wins on this build: ${wins}% (the incumbent made 48% on the plan-first build)"
awk -v w="$wins" 'BEGIN { exit (w+0 >= 38) ? 0 : 1 }' || { say "the incumbent lost its halberd duels on this build; not launching"; exit 1; }
say "the smoke on the world labs"
PORTS=2614,2615,2616,2617,2618 TRACE_PORT=2614 bash smoke20.sh 2>&1 | tee "$HERE/smoke20.out" | tail -40
grep -q "obs width: 237" "$HERE/smoke20.out" || { say "the smoke did not trace at 237; not launching"; exit 1; }
grep -q "slot verbs taken on [1-9]" "$HERE/smoke20.out" || { say "no slot verb taken in the smoke; not launching"; exit 1; }
say "the chain"
bash stage20.sh 2>&1 | tee "$HERE/stage20.out" | grep -E "^#####|^=== (train|export|p20)|trainer died|no policy"
say "launch20 done"
