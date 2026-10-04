#!/usr/bin/env bash
# The deploy question, with the power of two labs an arm: the wide net
# against the one pub57 runs, with the scaffold and alone, on fresh copies
# in one round.
set -u
cd "$(dirname "$0")"
R=/c/localdocs/ServUO-pub57
PY=$R/ml/.venv/Scripts/python.exe
MINUTES=${MINUTES:-10}
A=${A:-t-world-w}
B=${B:-t-world-c}
echo "=== fresh worlds  [$(date +%H:%M)]"
MODEL=$A bash prep-world-fleet.sh 2>&1 | grep -E "^==|robocopy|xception" | tail -12
for i in 1 2 3 4 5 6 7 8; do d=$([ $i = 1 ] && echo /c/localdocs/ServUO-lab || echo /c/localdocs/ServUO-lab$i); bash $d/Scripts/Custom/Combat/lab.sh say set fast max >/dev/null 2>&1; done
echo "=== windows: $A and $B, scaffold and alone, two labs each ($MINUTES min)  [$(date +%H:%M)]"
pids=""
for j in "h5-a-scaffold|1|$A|on|4" "h5-a-net|2|$A|off|0" \
         "h5-a-scaffold|3|$A|on|4" "h5-a-net|4|$A|off|0" \
         "h5-b-scaffold|5|$B|on|4" "h5-b-net|6|$B|off|0" \
         "h5-b-scaffold|7|$B|on|4" "h5-b-net|8|$B|off|0"; do
    IFS='|' read -r tag lab model compel weight <<< "$j"
    MODEL=$model COMPEL=$compel WEIGHT=$weight bash world-bar.sh "$tag" "$MINUTES" "$lab" > "bar-$tag-lab$lab.out" 2>&1 &
    pids="$pids $!"
done
for p in $pids; do wait "$p"; done
pool() { local name=$1; shift; { head -1 "$1"; for f in "$@"; do tail -n +2 "$f"; done; } > "pooled-$name.csv"; echo "--- $name ($#)"; $PY $R/ml/world/world_report.py "pooled-$name.csv" | sed -n '1,3p'; grep -c "stand-off" "pooled-$name.csv" | sed 's/^/    stand-offs: /'; }
pool h5-a-scaffold fights-h5-a-scaffold-lab1.csv fights-h5-a-scaffold-lab3.csv
pool h5-a-net fights-h5-a-net-lab2.csv fights-h5-a-net-lab4.csv
pool h5-b-scaffold fights-h5-b-scaffold-lab5.csv fights-h5-b-scaffold-lab7.csv
pool h5-b-net fights-h5-b-net-lab6.csv fights-h5-b-net-lab8.csv
echo "  a = $A,  b = $B"
grep -h "rlnet: loaded\|RlNet: loaded" bar-h5-*.out | sort | uniq -c | head -6
echo "=== head to head done  [$(date +%H:%M)]"
