#!/usr/bin/env bash
#
# After the fine-tune: rebuild lab1 with the last rig edits, score the tuned
# checkpoint and the two references in the field with the corrected driver,
# then an arena smoke to show the trial path still runs under the seam.
set -u
HERE=$(cd "$(dirname "$0")" && pwd)
LAB=/c/localdocs/ServUO-lab
TREE=/c/localdocs/ServUO-pub57
PY=$TREE/ml/.venv/Scripts/python.exe
say() { bash "$LAB/Scripts/Custom/Combat/lab.sh" say "$@" 2>&1 | grep -v '^> '; }

echo "== rebuild $(date +%H:%M:%S)"
cp "$TREE"/Scripts/Custom/Combat/Rl*.cs "$LAB/Scripts/Custom/Combat/"
bash "$LAB/Scripts/Custom/Combat/lab.sh" stop
( cd "$LAB" && dotnet build ServUO.sln -c Release -v q --nologo 2>&1 | grep -E " error |Error\(s\)" | head -5 )
bash "$LAB/Scripts/Custom/Combat/lab.sh" start | tail -1

for spec in "policy t-field-a" "kit t-party-e" "policy t-party-e"; do
    set -- $spec
    echo "=============== $1 $2 flock 3 $(date +%H:%M:%S)"
    MODEL=$2 bash "$HERE/field.sh" "$1" 300 3 2>&1 | grep -v "^field: on" | tail -8
done

echo "=============== arena smoke (PartySmoke, t-party-e) $(date +%H:%M:%S)"
say field off >/dev/null
say field clear >/dev/null
say econ recall >/dev/null
was=$(grep -c "RlBridge: trainer attached" "$LAB/Logs/boot.log" 2>/dev/null)
( cd "$TREE" && "$PY" -u ml/evaluate.py --model ml/runs/t-party-e/model --steps 100000000 --num-envs 240 --port 2595 ) > "$HERE/eval-arena-smoke.out" 2>&1 &
epid=$!
for _ in $(seq 1 40); do
    sleep 3
    [ "$(grep -c "RlBridge: trainer attached" "$LAB/Logs/boot.log" 2>/dev/null)" -gt "${was:-0}" ] && break
done
start=$(date +%s)
say batch Config/CombatLabPartySmoke.txt | tail -1
wait $epid
tail -2 "$HERE/eval-arena-smoke.out"
f=$(ls -t "$LAB"/Logs/CombatLab/*-summary.csv 2>/dev/null | head -1)
if [ -n "$f" ] && [ "$(date -r "$f" +%s)" -ge "$start" ]; then
    cp "$f" "$HERE/arena-smoke-summary.csv"
    echo "summary: $f"
    head -30 "$f" | cut -c1-140
fi
grep -c "RlField\|xception" "$LAB/Logs/boot.log" | sed 's/^/log lines matching RlField or exception: /'
grep -i "xception" "$LAB/Logs/boot.log" | tail -3
echo "== after done $(date +%H:%M:%S)"
