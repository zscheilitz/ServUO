#!/usr/bin/env bash
#
# One arm of the field experiment on lab1: a mining crew at Britain hills, a
# flock of harpies on the site, the crew and/or the harpies under the policy.
#
#   field.sh ARM [SECONDS] [FLOCK]
#
#   ARM       control      crew stock (no kit), harpies stock
#             kit          crew stock with the gatherer kit, harpies stock
#             policy       crew under the policy with the kit, harpies stock
#             policy-foes  both sides under the policy (harpies aid their kind)
#             stock-foes   crew under the policy with the kit, harpies stock + kin aid
#   SECONDS   wall seconds to run (default 600)
#   FLOCK     harpies kept up on the site (default 3)
#
# Env: MODEL (default t-party-e), SKILL (default 10 = sampled), BONUS (skill
# points on every fighting skill, default 0), HITS (default 0).
set -u
LAB=/c/localdocs/ServUO-lab
TREE=/c/localdocs/ServUO-pub57
PY=$TREE/ml/.venv/Scripts/python.exe
HERE=$(cd "$(dirname "$0")" && pwd)
MODEL=${MODEL:-t-party-e}
SKILL=${SKILL:-10}
BONUS=${BONUS:-0}
HITS=${HITS:-0}

arm=${1:?arm}
secs=${2:-600}
flock=${3:-3}
tag="$arm-$MODEL-s$SKILL-b$BONUS-h$HITS-f$flock"

say() { bash "$LAB/Scripts/Custom/Combat/lab.sh" say "$@" 2>&1 | grep -v '^> '; }

band=off; foes=off; kin=on; kit=none; evaluator=0
case "$arm" in
    control)     ;;
    kit)         kit=FieldMiner:gatherer-miner ;;
    policy)      band=on; kit=FieldMiner:gatherer-miner; evaluator=1 ;;
    policy-foes) band=on; foes=on; kit=FieldMiner:gatherer-miner; evaluator=1 ;;
    foes-only)   foes=on; kit=FieldMiner:gatherer-miner; evaluator=1 ;;
    *) echo "unknown arm $arm" >&2; exit 2 ;;
esac

echo "== $tag: crew $band, harpies $foes, kin $kin, kit $kit, bonus +$BONUS/+$HITS, $secs s wall, flock $flock"

# A clean slate: the last arm's crew, flock and score gone, its log filed.
say field off >/dev/null
say field redeploy off >/dev/null
say field clear >/dev/null
say econ recall >/dev/null
say field reset >/dev/null
rm -f "$LAB/Logs/CombatLab/field-encounters.csv" "$LAB/Logs/CombatLab/rl-endings.csv"

say field band "$band" >/dev/null
say field foes "$foes" >/dev/null
say field kin "$kin" >/dev/null
say field bonus "$BONUS" "$HITS" >/dev/null
say field kit "$kit" >/dev/null

epid=""
if [ "$evaluator" = 1 ]; then
    was=$(grep -c "RlBridge: trainer attached" "$LAB/Logs/boot.log" 2>/dev/null)
    if [ "${TRACE:-0}" = 1 ]; then
        # A bounded trace (trace.py saves only when its loop ends): TRACE_STEPS exchanges of 32 slots.
        ( cd "$TREE" && "$PY" -u ml/trace.py --model "ml/runs/$MODEL/model" --out "$HERE/trace-$tag.npz" --steps $((32 * ${TRACE_STEPS:-100000})) --seconds "${TRACE_SECS:-240}" --num-envs 32 --port 2595 --skill "$SKILL" ) > "$HERE/eval-$tag.out" 2>&1 &
    else
        ( cd "$TREE" && "$PY" -u ml/evaluate.py --model "ml/runs/$MODEL/model" --steps 200000000 --num-envs 32 --port 2595 --skill "$SKILL" ) > "$HERE/eval-$tag.out" 2>&1 &
    fi
    epid=$!
    for _ in $(seq 1 40); do
        sleep 3
        [ "$(grep -c "RlBridge: trainer attached" "$LAB/Logs/boot.log" 2>/dev/null)" -gt "${was:-0}" ] && break
    done
    echo "evaluator: pid $epid, $(grep -c 'trainer attached' "$LAB/Logs/boot.log") attach(es) in the log"
fi

say field on | tail -1
say field deploy | tail -1
say field flock Harpy "$flock" | tail -1
say field redeploy on >/dev/null

start=$(date +%s)
while [ $(( $(date +%s) - start )) -lt "$secs" ]; do
    sleep 30
    if [ -n "$epid" ] && ! kill -0 "$epid" 2>/dev/null; then
        echo "evaluator exited early:"; tail -3 "$HERE/eval-$tag.out"
        break
    fi
    say field status | sed -n 1p
done

say field report > "$HERE/report-$tag.txt"
say field off >/dev/null
[ -n "$epid" ] && kill "$epid" 2>/dev/null
cp "$LAB/Logs/CombatLab/field-encounters.csv" "$HERE/field-$tag.csv" 2>/dev/null
cp "$LAB/Logs/CombatLab/rl-endings.csv" "$HERE/endings-$tag.csv" 2>/dev/null
cat "$HERE/report-$tag.txt"
"$PY" "$HERE/field_report.py" "$HERE/field-$tag.csv"
