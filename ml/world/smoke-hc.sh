#!/usr/bin/env bash
# The heal-credit smoke: the stage-C fleet layout from the tree (RlHeals in), 60k steps from
# t-world-20c on the four world labs, a trace of the smoke model on lab5, the checks, the shard side.
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57; W=$R/ml/world; PY=$R/ml/.venv/Scripts/python.exe
DEAL="1/0:2,0/1:2,0.7/0.3:2,0.5/0.5:2,0.3/0.7:1,0.2/0.8:1"
say() { printf '\n=== %s  [%s]\n' "$*" "$(date +%H:%M)"; }
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
export PREV=t-world-20c STEPS=60000 ROSTER=b ARENA="1 2 3 4" REGIONS="5:britain 6:vesper 7:minoc 8:cove"
export ARENA_BATCHES="3:Config/CombatLabMulti18Mixed.txt 4:Config/CombatLabMulti18Mixed.txt"
say "the fleet from the tree, with the heal credit"
NAME=smoke-hc bash "$HERE/p20.sh" prep 2>&1 | grep -E "^==|Error|FAILED|lab[0-9]:" | tail -14
grep -c "RlHeals\|heal credit" "$(lab_dir 5)/Logs/boot.log" | sed 's/^/lab5 boot mentions of the credit: /'
say "smoke-hc: 60000 steps from t-world-20c on the world labs 5-8"
rm -rf "$R/ml/runs/smoke-hc"
( cd $R && "$PY" -u ml/train_ppo.py --out ml/runs/smoke-hc --init ml/runs/t-world-20c/model --steps 60000 \
      --num-envs 180 --n-steps 32 --ports 2615,2616,2617,2618 --gamma 0.999 --seed 0 --net-arch 128,128 \
      --motive-deal "$DEAL" --time-cost 0.3 --critic-warmup 0 ) > "$HERE/smoke-hc-train.out" 2>&1
grep -E '^steps|Traceback|Error' "$HERE/smoke-hc-train.out" | tail -3
say "trace 240 s of smoke-hc on lab5"
out=$(cygpath -w "$HERE/trace-smoke-hc.npz")
( cd $R && "$PY" -u ml/trace.py --model ml/runs/smoke-hc/model --out "$out" --num-envs 60 --port 2615 --seconds 240 --skill 10 ) > "$HERE/smoke-hc-trace.out" 2>&1
tail -1 "$HERE/smoke-hc-trace.out"
"$PY" $HERE/healcredit_check.py "$HERE/trace-smoke-hc.npz" 2>&1
"$PY" $W/smoke20_check.py "$HERE/trace-smoke-hc.npz" 2>&1 | grep -E "slot verbs|worst-hurt|named slot|landed|self heals"
say "the shard side"
for i in 5 6 7 8; do d=$(lab_dir $i); printf 'lab%s: exceptions %s; ' "$i" "$(grep -ci 'exception' "$d/Logs/boot.log")"; bash $W/world.sh -d "$d" say status 2>/dev/null | grep -i "heal credit" | head -1; done
grep -h -A3 -i 'exception' "$(lab_dir 5)/Logs/boot.log" | grep -v "^--" | head -6
say "smoke-hc done"
