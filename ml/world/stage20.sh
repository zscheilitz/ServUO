#!/usr/bin/env bash
#
# The protocol 20 chain: two stages of eighty million steps from the
# incumbent (19b, the ledger's 160M, lost the halberd duels: 18% wins to the
# incumbent's 48% on one build), three arena labs rather than two to hold the
# duels, the regions and the roster deal rotated; then the fleet to the arena for the four
# duel bars of the result, and a fresh-world round of it against the
# incumbent. Eleven to twelve hours.
#
#   stage20.sh                      env: STEPS (80000000), FROM (t-world-19b)
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57
W=$R/ml/world
L=/c/localdocs/ServUO-lab
L2=/c/localdocs/ServUO-lab2
STEPS=${STEPS:-80000000}
FROM=${FROM:-t-world-c}
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }

say "stage A: t-world-20a from $FROM -- three arena labs; Britain, Vesper, Skara, Minoc, Yew; roster c"
PREV=$FROM NAME=t-world-20a STEPS=$STEPS ROSTER=c ARENA="1 2 3" REGIONS="4:britain 5:vesper 6:skara 7:minoc 8:yew" bash p20.sh prep train export
[ -f "$R/ml/runs/t-world-20a/policy.rlnet" ] || { say "stage A left no policy; stopping"; exit 1; }

say "stage B: t-world-20b from 20a -- three arena labs; Cove, Trinsic, Britain, Yew, Britain south; roster a"
PREV=t-world-20a NAME=t-world-20b STEPS=$STEPS ROSTER=a ARENA="1 2 3" REGIONS="4:cove 5:trinsic 6:britain 7:yew 8:britsouth" bash p20.sh prep train export
[ -f "$R/ml/runs/t-world-20b/policy.rlnet" ] || { say "stage B left no policy; stopping"; exit 1; }

say "the fleet to the arena, the four duel bars of 20b"
for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
SKIP_SMOKE=1 bash $W/prep-lab1-arena.sh 2>&1 | grep -E "^==|Error|FAILED"
for f in $(comm -13 <(ls $L/Config | sort) <(ls $L2/Config | sort)); do cp "$L2/Config/$f" "$L/Config/"; done
bash $L/Scripts/Custom/Combat/lab.sh stop 2>&1 | tail -1
bash $R/ml/party/unify_labs.sh 1 2 3 4 5 6 7 8 | tail -2
for i in 1 2 3 4; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" start 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
sleep 40
bash $W/bars-four.sh t-world-20b 2>&1 | tail -6

say "the fresh-world round: 20b against t-world-c, scaffold and alone, two labs an arm"
A=t-world-20b B=t-world-c MINUTES=10 bash $W/headtohead5.sh 2>&1 | tail -24

say "the ledger of the two stages"
for n in t-world-20a t-world-20b; do
    printf '%-12s ' "$n"; grep -E '^steps' "$HERE/train-$n.out" | tail -1 | cut -c1-90
done
say "stage20 done"
