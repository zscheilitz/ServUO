#!/usr/bin/env bash
#
# Fine-tune a party checkpoint on the field itself: the crew under the
# learner, harpies stock with kin aid, the kit on, a dead crew replaced.
#
#   ftrain.sh NAME [STEPS] [FLOCK]      env: INIT (default t-party-e)
set -u
LAB=/c/localdocs/ServUO-lab
TREE=/c/localdocs/ServUO-pub57
PY=$TREE/ml/.venv/Scripts/python.exe
HERE=$(cd "$(dirname "$0")" && pwd)
INIT=${INIT:-t-party-e}
name=${1:?name}
steps=${2:-400000}
flock=${3:-3}

say() { bash "$LAB/Scripts/Custom/Combat/lab.sh" say "$@" 2>&1 | grep -v '^> '; }

echo "== train $name from $INIT: $steps steps, crew under the learner, flock $flock  $(date +%H:%M:%S)"
say field off >/dev/null
say field redeploy off >/dev/null
say field clear >/dev/null
say econ recall >/dev/null
say field reset >/dev/null
rm -f "$LAB/Logs/CombatLab/field-encounters.csv" "$LAB/Logs/CombatLab/rl-endings.csv"
say field band on >/dev/null
say field foes off >/dev/null
say field kin on >/dev/null
say field bonus 0 0 >/dev/null
say field kit FieldMiner:gatherer-miner >/dev/null

was=$(grep -c "RlBridge: trainer attached" "$LAB/Logs/boot.log" 2>/dev/null)
mkdir -p "$TREE/ml/runs/$name"
( cd "$TREE" && "$PY" -u ml/train_ppo.py --out "ml/runs/$name" --init "ml/runs/$INIT/model" --steps "$steps" \
      --num-envs 16 --n-steps 64 --port 2595 --gamma 0.999 --seed 0 --net-arch 128,128 ) > "$HERE/train-$name.out" 2>&1 &
tpid=$!
for _ in $(seq 1 40); do
    sleep 3
    [ "$(grep -c "RlBridge: trainer attached" "$LAB/Logs/boot.log" 2>/dev/null)" -gt "${was:-0}" ] && break
done
echo "trainer: pid $tpid"

say field on | tail -1
say field deploy | tail -1
say field flock Harpy "$flock" | tail -1
say field redeploy on >/dev/null

start=$(date +%s)
while kill -0 "$tpid" 2>/dev/null; do
    sleep 120
    echo "--- $(( ($(date +%s) - start) / 60 )) min: $(tail -1 "$HERE/train-$name.out" | cut -c1-100)"
    say field report | head -1
done

say field report > "$HERE/report-train-$name.txt"
say field off >/dev/null
cp "$LAB/Logs/CombatLab/field-encounters.csv" "$HERE/field-train-$name.csv" 2>/dev/null
cp "$LAB/Logs/CombatLab/rl-endings.csv" "$HERE/endings-train-$name.csv" 2>/dev/null
echo "== done $(date +%H:%M:%S)"
tail -3 "$HERE/train-$name.out"
cat "$HERE/report-train-$name.txt" | head -3
ls -la "$TREE/ml/runs/$name/"
