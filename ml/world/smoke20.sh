#!/usr/bin/env bash
#
# The protocol 20 smoke, on a fleet p20.sh has prepped: a short trainer on
# the six world labs grown from 19b with the nine slot verbs at their
# prior, a trace on one world lab, the checks (ml/world/smoke20_check.py).
#
#   smoke20.sh            env: PREV (t-world-19b), STEPS (60000), TRACE_SECONDS (240)
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57
PY=$R/ml/.venv/Scripts/python.exe
PREV=${PREV:-t-world-c}
STEPS=${STEPS:-60000}
TRACE_SECONDS=${TRACE_SECONDS:-240}
DEAL="1/0:2,0/1:2,0.7/0.3:2,0.5/0.5:2,0.3/0.7:1,0.2/0.8:1"
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
say() { printf '\n=== %s  [%s]\n' "$*" "$(date +%H:%M)"; }

say "smoke20: $STEPS steps from $PREV on the world labs 3-8, the slot verbs at logit 9"
rm -rf "$R/ml/runs/smoke20"
( cd $R && "$PY" -u ml/train_ppo.py --out ml/runs/smoke20 --init "ml/runs/$PREV/model" --steps "$STEPS" \
      --num-envs 180 --n-steps 32 --ports ${PORTS:-2614,2615,2616,2617,2618} --gamma 0.999 --seed 0 --net-arch 128,128 \
      --new-action-logit 9 --motive-deal "$DEAL" --time-cost 0.3 --critic-warmup 0 ) > "$HERE/smoke20-train.out" 2>&1
grep -E 'grown|reset action|^steps|Traceback|Error' "$HERE/smoke20-train.out" | tail -8

say "trace $TRACE_SECONDS s of smoke20 on lab4"
out=$(cygpath -w "$HERE/trace-smoke20.npz")
( cd $R && "$PY" -u ml/trace.py --model ml/runs/smoke20/model --out "$out" --num-envs 60 --port ${TRACE_PORT:-2614} --seconds "$TRACE_SECONDS" --skill 10 ) > "$HERE/smoke20-trace.out" 2>&1
tail -2 "$HERE/smoke20-trace.out"
"$PY" $R/ml/world/smoke20_check.py "$HERE/trace-smoke20.npz" 2>&1

say "the shard side"
for i in 4 5 6 7 8; do
    d=$(lab_dir $i)
    printf 'lab%s: exceptions %s; ' "$i" "$(grep -ci 'exception' "$d/Logs/boot.log")"
    awk -F, 'NR>1{o[$11]++; n++} END{printf "fights %d  ", n; for (k in o) printf "%s %d  ", k, o[k]}' "$d/Logs/RlWorld/fights.csv" 2>/dev/null
    echo
done
grep -h -A3 -i 'exception' "$(lab_dir 4)/Logs/boot.log" | grep -v "^--" | head -8
grep -h "RlNet: loaded" "$(lab_dir 4)/Logs/boot.log" | tail -1 | cut -c1-200
say "smoke20 done"
