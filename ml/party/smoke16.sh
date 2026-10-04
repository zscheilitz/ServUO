#!/usr/bin/env bash
#
# Protocol 16 smoke on lab1 alone: the party wire. Boot lab1 on the new build,
# run the party shapes scripted with nobody on the bridge (the trial machinery
# with four and eight to a side), then a 30k-step trainer grown from t-rnd-700
# (155->224 fields, 53->61 actions) on the smoke batch, then a trace of it,
# and read the trace for the party fields, the party verbs and the endings.
# Leaves lab1 stopped.
set -u
cd "$(dirname "$0")"; HERE=$PWD
TREE=/c/localdocs/ServUO-pub57
PY=$TREE/ml/.venv/Scripts/python.exe
D=/c/localdocs/ServUO-lab
S="bash $D/Scripts/Custom/Combat/lab.sh"
PREV=${PREV:-t-rnd-700}

[ -f "$TREE/ml/runs/$PREV/model.zip" ] || { echo "no checkpoint at ml/runs/$PREV/model.zip" >&2; exit 1; }

bash gen_party.sh 1
mv -f "$D/Logs/CombatLab/rl-endings.csv" "$D/Logs/CombatLab/rl-endings-before-smoke16.csv" 2>/dev/null

echo "=== boot lab1  [$(date +%H:%M)]"
$S start 2>&1 | tail -1
sleep 45
grep -h "RlBridge: listening" "$D/Logs/boot.log" | tail -1
grep -h "RlParty:" "$D/Logs/boot.log" | tail -6
grep -c 'Exception' "$D/Logs/boot.log" | sed 's/^/boot.log exceptions: /'
$S say set fast max | tail -1
$S say gear gatherer-woodsman | head -12
$S say gear gatherer-herbalist | head -6

echo "=== scripted control: the party shapes with nobody on the bridge  [$(date +%H:%M)]"
start=$(date +%s)
$S say batch Config/CombatLabPartySmokeControl.txt | tail -1
for t in $(seq 1 60); do
    sleep 5
    f=$(ls -t "$D"/Logs/CombatLab/*-summary.csv 2>/dev/null | head -1)
    [ -n "$f" ] && [ "$(date -r "$f" +%s)" -ge "$start" ] && break
done
f=$(ls -t "$D"/Logs/CombatLab/*-summary.csv 2>/dev/null | head -1)
echo "--- summary $(basename "$f")"
cut -d, -f2,4,6,8,9,10,11,12,13 "$f" | column -t -s, | head -12
t=$(ls -t "$D"/Logs/CombatLab/*-trials.csv 2>/dev/null | head -1)
echo "--- notes: $(cut -d, -f28- "$t" | grep -v '^$' | sort | uniq -c | sort -rn | head -6 | tr '\n' ';')"
echo "--- barks in the scripted control (should be none): $(grep -c 'bark\.' "$t")"

echo "=== train 30k from $PREV, grown  [$(date +%H:%M)]"
( cd "$TREE" && "$PY" -u ml/train_ppo.py --out ml/runs/smoke16 --steps 30000 --num-envs 300 --ports 2595 \
      --gamma 0.999 --net-arch 128,128 --init "ml/runs/$PREV/model" --critic-warmup 0 --n-steps 32 ) > smoke16-train.out 2>&1 &
T=$!
sleep 10
$S say batch Config/CombatLabPartySmoke.txt | tail -1
wait $T
grep -E 'grown|^steps|Traceback|Error' smoke16-train.out | tail -6
grep -h "trainer attached" "$D/Logs/boot.log" | tail -1
$S say abort >/dev/null 2>&1; sleep 3

echo "=== trace 60k of smoke16 on the smoke batch  [$(date +%H:%M)]"
( cd "$TREE" && "$PY" -u ml/trace.py --model ml/runs/smoke16/model --out "$HERE/trace-smoke16.npz" --steps 60000 --num-envs 300 --port 2595 --skill 10 ) > smoke16-trace.out 2>&1 &
T=$!
sleep 8
$S say batch Config/CombatLabPartySmoke.txt | tail -1
wait $T
tail -2 smoke16-trace.out
"$PY" smoke16_check.py trace-smoke16.npz 2>&1
$S say abort >/dev/null 2>&1; sleep 3

echo "=== shard side  [$(date +%H:%M)]"
grep -i 'exception\|error' "$D/Logs/CombatLab/control.txt.out" | tail -5
grep -ci 'exception' "$D/Logs/boot.log" | sed 's/^/boot.log exceptions now: /'
grep -A3 -i 'exception' "$D/Logs/boot.log" | grep -v "^--" | head -12
grep -h "returned .* action\|RlBridge: step" "$D/Logs/boot.log" | tail -3
E="$D/Logs/CombatLab/rl-endings.csv"
echo "--- endings header: $(head -1 "$E")"
echo "--- endings by party size / ending:"
[ -f "$E" ] && grep -v "^tick" "$E" | awk -F, '{print $11"v"$12, $6}' | sort | uniq -c | sort -rn | head -14
echo "--- barks said (trials CSV breakdown):"
t=$(ls -t "$D"/Logs/CombatLab/*-trials.csv 2>/dev/null | head -1)
grep -o 'bark\.[a-z]*=[0-9]*' "$t" | awk -F= '{s[$1]+=$2} END {for (k in s) print k, s[k]}'
$S stop | tail -1
echo "=== smoke done  [$(date +%H:%M)]"
