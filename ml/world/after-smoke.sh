#!/usr/bin/env bash
# After the re-smoke: the incumbent grown to protocol 20 with ZERO training steps, traced on lab5 (the
# clean comparator the smoke-grown net was not); then stage W.
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57; W=$R/ml/world; PY=$R/ml/.venv/Scripts/python.exe
DEAL="1/0:2,0/1:2,0.7/0.3:2,0.5/0.5:2,0.3/0.7:1,0.2/0.8:1"
say() { printf '\n##### %s  [%s]\n' "$*" "$(date '+%m-%d %H:%M')"; }
until grep -q "^=== smoke-hc done" "$HERE/smoke-hc2.out" 2>/dev/null; do sleep 20; done
say "the incumbent grown to protocol 20 with zero steps, traced on lab5"
rm -rf "$R/ml/runs/c-grown"
( cd $R && "$PY" -u ml/train_ppo.py --out ml/runs/c-grown --init ml/runs/t-world-c/model --steps 0 \
      --num-envs 60 --n-steps 32 --ports 2615 --gamma 0.999 --seed 0 --net-arch 128,128 \
      --new-action-logit 9 --motive-deal "$DEAL" --time-cost 0.3 --critic-warmup 0 ) > "$HERE/c-grown-train.out" 2>&1
grep -E "grown|saved|Traceback|Error" "$HERE/c-grown-train.out" | tail -3 | cut -c1-160
ls "$R/ml/runs/c-grown/" 2>&1 | head -3
out=$(cygpath -w "$HERE/trace-c-grown-world.npz")
( cd $R && "$PY" -u ml/trace.py --model ml/runs/c-grown/model --out "$out" --num-envs 60 --port 2615 --seconds 240 --skill 10 ) > "$HERE/trace-c-grown-world.out" 2>&1
tail -1 "$HERE/trace-c-grown-world.out"
"$PY" $HERE/selfheal_check.py "$HERE/trace-c-grown-world.npz" 2>&1 | tail -8
"$PY" $HERE/selfheal_bypair.py "$HERE/trace-c-grown-world.npz" 2>&1
"$PY" $HERE/precast_check.py "$HERE/trace-c-grown-world.npz" 2>&1
say "stage W"
bash "$HERE/stage20w.sh"
