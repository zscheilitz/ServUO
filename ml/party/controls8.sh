#!/usr/bin/env bash
#
# The eight-on-eight scripted control again, on one idle lab, with the mixed
# roster led by its mage so its cells no longer share a row with the GM
# eight's. Appends to results-controls.txt and rewrites summary-E8v8-ctl.csv.
#
#   controls8.sh [lab-n]
set -u
cd "$(dirname "$0")"
n=${1:-1}
D=$([ "$n" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$n")
S="bash $D/Scripts/Custom/Combat/lab.sh"
start=$(date +%s)
$S say set fast max >/dev/null 2>&1
$S say set concurrency 30 >/dev/null 2>&1
$S say batch Config/CombatLabParty8v8Control.txt | tail -1
for t in $(seq 1 360); do
    sleep 5
    f=$(ls -t "$D"/Logs/CombatLab/*-summary.csv 2>/dev/null | head -1)
    [ -n "$f" ] && [ "$(date -r "$f" +%s)" -ge "$start" ] && break
done
f=$(ls -t "$D"/Logs/CombatLab/*-summary.csv 2>/dev/null | head -1)
if [ -n "$f" ] && [ "$(date -r "$f" +%s)" -ge "$start" ]; then
    printf '%-16s %5s of %s\n' "E8v8-ctl2" "$(awk -F, 'NR>1 {w+=$9} END {print w+0}' "$f")" "$(awk -F, 'NR>1 {n+=$8} END {print n+0}' "$f")" >> results-controls.txt
    cp -f "$f" summary-E8v8-ctl.csv
    tail -1 results-controls.txt
else
    echo "controls8: no summary"
fi
$S say set concurrency 60 >/dev/null 2>&1
