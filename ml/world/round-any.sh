#!/usr/bin/env bash
# The balanced run's exam: the labs back to the arena, the fourteen duel
# bars for t-world-q (did the even split hold the duels?), then the archer
# shapes for q against p in one round (did it keep the bow work?).
set -u
cd "$(dirname "$0")"
L=/c/localdocs/ServUO-lab
L2=/c/localdocs/ServUO-lab2
echo "== labs to the arena $(date +%T)"
for i in 1 2 3 4 5 6 7 8; do d=$([ $i = 1 ] && echo /c/localdocs/ServUO-lab || echo /c/localdocs/ServUO-lab$i); bash $d/Scripts/Custom/Combat/lab.sh stop 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
SKIP_SMOKE=1 bash prep-lab1-arena.sh 2>&1 | grep -E "^==|Error|FAILED|skirmish|WorldA"
for f in $(comm -13 <(ls $L/Config | sort) <(ls $L2/Config | sort)); do cp $L2/Config/$f $L/Config/; done
bash $L/Scripts/Custom/Combat/lab.sh stop 2>&1 | tail -1
NAME=${NAME:-t-world-q} bash world17.sh fleet bars
echo "== the archer shapes: q against p, one round $(date +%T)"
NAME=${NAME:-t-world-q} PREV=${PREV:-t-world-p} bash world17.sh skirmishpair
echo "== round done $(date +%T)"
