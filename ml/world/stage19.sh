#!/usr/bin/env bash
#
# The protocol 19 chain: three stages of eighty million steps, each from
# the last, the regions and the roster deal rotated so no stage sees the
# same ground with the same companies, the duels interleaved throughout;
# then the duel bars and a fresh-world round of the result against the
# incumbent. Fourteen to fifteen hours.
#
#   stage19.sh                      env: STEPS (80000000), FROM (t-world-c)
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57
STEPS=${STEPS:-80000000}
FROM=${FROM:-t-world-c}
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }

say "stage A: t-world-19a from $FROM -- Britain, Yew, Minoc, Cove, Vesper, Trinsic; roster a"
PREV=$FROM NAME=t-world-19a STEPS=$STEPS ROSTER=a REGIONS="3:britain 4:yew 5:minoc 6:cove 7:vesper 8:trinsic" bash p19.sh prep train export
[ -f "$R/ml/runs/t-world-19a/policy.rlnet" ] || { say "stage A left no policy; stopping"; exit 1; }

say "stage B: t-world-19b from 19a -- Skara, Britain south, Yew, Trinsic, Cove, Britain; roster b"
PREV=t-world-19a NAME=t-world-19b STEPS=$STEPS ROSTER=b REGIONS="3:skara 4:britsouth 5:yew 6:trinsic 7:cove 8:britain" bash p19.sh prep train export
[ -f "$R/ml/runs/t-world-19b/policy.rlnet" ] || { say "stage B left no policy; stopping"; exit 1; }

say "stage C: t-world-19c from 19b -- Britain, Vesper, Skara, Minoc, Britain south, Yew; roster c"
PREV=t-world-19b NAME=t-world-19c STEPS=$STEPS ROSTER=c REGIONS="3:britain 4:vesper 5:skara 6:minoc 7:britsouth 8:yew" bash p19.sh prep train export
[ -f "$R/ml/runs/t-world-19c/policy.rlnet" ] || { say "stage C left no policy; stopping"; exit 1; }

say "the duel bars of 19c (four labs)"
bash $R/ml/world/bars-four.sh t-world-19c 2>&1 | tail -20

say "the fresh-world round: 19c against $FROM, scaffold and alone, two labs an arm"
A=t-world-19c B=$FROM MINUTES=10 bash $R/ml/world/headtohead5.sh 2>&1 | tail -24

say "the ledger of the three stages"
for n in t-world-19a t-world-19b t-world-19c; do
    printf '%-12s ' "$n"; grep -E '^steps' "$HERE/train-$n.out" | tail -1 | cut -c1-90
done
say "stage19 done"
