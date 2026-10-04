#!/usr/bin/env bash
#
# Phase D of the party work: the party verbs given a prior they can be
# sampled at. The bark rows of t-party-c still carry the prior of two they
# were grown with and zero weights: a trained head's top logit is about
# thirteen, so at two they were eleven nats down and never chosen once in
# 797k traced decisions. Reset at nine they are sampled a percent or two of
# the time, which is enough to be learned about either way.
#
#   party3.sh [stages]      stages default: d evald
#
#   d         t-party-d: t-party-c continued on phase A's batch with the
#             eight party rows reset (TRAIN_EXTRA carries the flags)
#   evald     the fourteen duel bars, the party bars argmax and sampled, a
#             trace of the four gatherers for the verb counts
set -u
cd "$(dirname "$0")"
HERE=$PWD
say() { printf '\n=== %s  [%s]\n' "$*" "$(date +%H:%M)"; }
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_port() { [ "$1" = 1 ] && echo 2595 || echo "$((2610 + $1))"; }
TREE=/c/localdocs/ServUO-pub57
PY=$TREE/ml/.venv/Scripts/python.exe
PREV=${PREV:-t-party-d}
NAME=${NAME:-t-party-e}
STEPS=${STEPS:-20000000}
KITS14="Mage MageStr MedMage Halberd Archer OpenHalberd OpenArcher OpenMageStr OpenSword OpenMace OpenAll OpenDumpStr OpenDumpDex OpenDumpInt"
STAGES=${*:-"rebuild e evale"}

stop_fleet() {
    for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1; done
    sleep 5
}

rotate() {
    local name=$1 tag=$2 i f
    for i in 1 2 3 4 5 6 7 8; do
        for f in "$(lab_dir $i)/Logs/CombatLab/rl-endings.csv" "$(lab_dir $i)/Logs/CombatLab/rl-builds.csv"; do
            [ -f "$f" ] && mv -f "$f" "${f%.csv}-$name-$tag.csv"
        done
    done
}

set_concurrency() {
    local n=$1 i
    for i in 1 2 3 4 5 6 7 8; do
        bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say set concurrency "$n" >/dev/null 2>&1
    done
}

watch_start() {
    local name=$1 t
    for t in $(seq 1 24); do
        sleep 15
        if grep -q 'arena site(s) found' "$(lab_dir 1)/Logs/boot.log" 2>/dev/null; then break; fi
    done
    for t in $(seq 1 40); do
        sleep 15
        grep -qE '^steps +[1-9]' "train-$name.out" 2>/dev/null && return 0
        grep -qE 'Traceback' "train-$name.out" 2>/dev/null && return 1
    done
    return 1
}

attached_batch() {
    local d=$1 batch=$2 was t
    was=$(grep -c "RlBridge: trainer attached" "$d/Logs/boot.log" 2>/dev/null)
    for t in $(seq 1 60); do
        sleep 3
        [ "$(grep -c "RlBridge: trainer attached" "$d/Logs/boot.log" 2>/dev/null)" -gt "${was:-0}" ] && break
    done
    bash "$d/Scripts/Custom/Combat/lab.sh" say batch "Config/$batch" 2>&1 | tail -1
}

score() {
    local tag=$1 f=$2
    if [ -n "$f" ] && [ -f "$f" ]; then
        printf '%-16s %5s of %s\n' "$tag" "$(awk -F, 'NR>1 {w+=$9} END {print w+0}' "$f")" "$(awk -F, 'NR>1 {n+=$8} END {print n+0}' "$f")" >> "$RESULTS"
        cp -f "$f" "summary-$tag.csv"
    else
        printf '%-16s no summary\n' "$tag" >> "$RESULTS"
    fi
}

eval_one() {
    local i=$1 job=$2 tag batch model envs extra d port start f e
    IFS='|' read -r tag batch model envs extra <<< "$job"
    d=$(lab_dir "$i"); port=$(lab_port "$i")
    start=$(date +%s)
    bash "$d/Scripts/Custom/Combat/lab.sh" say set fast max >/dev/null 2>&1
    ( cd "$TREE" && "$PY" -u ml/evaluate.py --model "ml/runs/$model/model" --steps $((envs * 12000)) --num-envs "$envs" --port "$port" $extra ) > "eval-$model-$tag.out" 2>&1 &
    e=$!
    attached_batch "$d" "$batch" >/dev/null
    wait $e
    bash "$d/Scripts/Custom/Combat/lab.sh" say abort >/dev/null 2>&1
    f=$(ls -t "$d"/Logs/CombatLab/*-summary.csv 2>/dev/null | head -1)
    if [ -n "$f" ] && [ "$(date -r "$f" +%s)" -ge "$start" ]; then score "$tag" "$f"; else score "$tag" ""; fi
}

fleet_jobs() {
    local fn=$1; shift
    local i=0 pids="" j p
    for j in "$@"; do
        i=$((i + 1))
        "$fn" "$i" "$j" &
        pids="$pids $!"
        if [ "$i" = 8 ]; then
            for p in $pids; do wait "$p"; done
            i=0; pids=""
        fi
    done
    for p in $pids; do wait "$p"; done
}

train() {
    local name=$1 prev=$2 batch=$3 envs=$4 nsteps=$5 conc=$6
    say "train $name from $prev on $batch (envs $envs, n-steps $nsteps, concurrency $conc; ${TRAIN_EXTRA:-no extras})"
    set_concurrency "$conc"
    KITS=" " NUM_ENVS=$envs EXTRA="--n-steps $nsteps ${TRAIN_EXTRA:-}" \
    INIT=ml/runs/$prev/model NET_ARCH=128,128 WARMUP=0 \
        bash multi_arm.sh "$name" "$STEPS" "$batch" > "$name.out" 2>&1 &
    local arm=$!
    if ! watch_start "$name"; then
        echo "party4: $name never took a step; stopping" >&2
        kill $arm 2>/dev/null
        powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='python.exe'\" | Where-Object { \$_.CommandLine -like '*train_ppo.py*' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force }" >/dev/null 2>&1
        return 1
    fi
    wait $arm
    grep -E 'grown|reset action|^steps' "train-$name.out" | tail -3
    [ -f "$TREE/ml/runs/$name/model.zip" ] || { echo "party4: $name wrote no model; stopping" >&2; return 1; }
    set_concurrency 60
}

bars14() {
    local name=$1 jobs=() k
    say "duel bars: $name on the fourteen"
    RESULTS="results-$name.txt"
    for k in $KITS14; do jobs+=("$k|CombatLab${k}EvalAll.txt|$name|60|"); done
    fleet_jobs eval_one "${jobs[@]}"
}

party_bars() {
    local name=$1
    say "party bars: $name (argmax, then sampled at skill 10)"
    RESULTS="results-$name.txt"
    set_concurrency 60
    fleet_jobs eval_one \
        "G4v1|CombatLabPartyG4EvalAll.txt|$name|240|" \
        "N4v1|CombatLabPartyN4EvalAll.txt|$name|240|" \
        "One4|CombatLabPartyOne4Eval.txt|$name|60|" \
        "G4v1-s10|CombatLabPartyG4EvalAll.txt|$name|240|--skill 10" \
        "N4v1-s10|CombatLabPartyN4EvalAll.txt|$name|240|--skill 10" \
        "One4-s10|CombatLabPartyOne4Eval.txt|$name|60|--skill 10"
    set_concurrency 30
    fleet_jobs eval_one \
        "E8v8|CombatLabParty8v8Eval.txt|$name|240|" \
        "M8v8|CombatLabParty8v8Mirror.txt|$name|480|" \
        "E8v8-s10|CombatLabParty8v8Eval.txt|$name|240|--skill 10"
    set_concurrency 60
    cat "$RESULTS"
}

trace_party() {
    local name=$1 d
    d=$(lab_dir 1)
    say "trace: $name, four gatherers against the kits, sampled"
    bash "$d/Scripts/Custom/Combat/lab.sh" say set fast max >/dev/null 2>&1
    ( cd "$TREE" && "$PY" -u ml/trace.py --model "ml/runs/$name/model" --out "$HERE/trace-$name.npz" \
          --steps 800000 --num-envs 240 --port 2595 --skill 10 ) > "trace-$name.out" 2>&1 &
    local p=$!
    attached_batch "$d" "CombatLabPartyG4EvalAll.txt"
    wait $p
    bash "$d/Scripts/Custom/Combat/lab.sh" say abort >/dev/null 2>&1
    tail -1 "trace-$name.out"
    "$PY" smoke16_check.py "trace-$name.npz" > "verbs-$name.txt" 2>&1
    head -20 "verbs-$name.txt"
}

boot_fleet() {
    local i d n crash
    bash gen_party.sh 1
    bash unify_labs.sh 1 2 3 4 5 6 7 8 | tail -3
    for i in 1 2 3 4 5 6 7 8; do
        d=$(lab_dir $i)
        bash "$d/Scripts/Custom/Combat/lab.sh" start 2>&1 | tail -1
        n=$(powershell -NoProfile -Command \
            "@(Get-CimInstance Win32_Process -Filter \"Name='ServUO.exe'\" | Where-Object { \$_.ExecutablePath -eq '$(cygpath -w "$d")\ServUO.exe' }).Count" \
            2>/dev/null | tr -d '\r')
        crash=$(find "$d" -maxdepth 1 -name 'Crash *.log' -newermt '-10 minutes' 2>/dev/null | wc -l)
        printf 'lab%-3s processes=%s fresh-crash-logs=%s\n' "$i" "$n" "$crash"
        [ "$n" = "1" ] && [ "$crash" = "0" ] || return 1
    done
    sleep 20
    for i in 1 2 3 4 5 6 7 8; do
        grep -h "RlBridge: listening" "$(lab_dir $i)/Logs/boot.log" 2>/dev/null | tail -1 | sed "s/^/lab$i: /"
        bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say set fast max >/dev/null 2>&1
    done
}

say "party4: $PREV -> $NAME; stages: $STAGES"
for stage in $STAGES; do
    case $stage in
        rebuild)
            stop_fleet
            cp "$TREE"/Scripts/Custom/Combat/Rl*.cs "$(lab_dir 1)/Scripts/Custom/Combat/"
            grep '^RlDeathCost' "$(lab_dir 1)/Config/CombatLab.cfg"
            out=$(cd "$(lab_dir 1)" && dotnet build ServUO.sln -c Release -v q --nologo 2>&1)
            echo "$out" | grep -E " error |Error\(s\)" | head -5
            echo "$out" | grep -q " 0 Error(s)" || { echo "party4: lab1 BUILD FAILED" >&2; exit 1; }
            grep -c 'Survey(' "$(lab_dir 1)/Scripts/Custom/Combat/Arena.cs" | sed 's/^/lab patch present: /'
            grep -c 'Int64.MinValue / 4' "$(lab_dir 1)/Scripts/Custom/Combat/RlTactic.cs" | sed 's/^/bark cooldown fix present: /'
            boot_fleet || { echo "party4: fleet failed to boot; stopping" >&2; exit 1; }
            ;;
        e)
            [ -f "$TREE/ml/runs/$PREV/model.zip" ] || { echo "party4: no checkpoint at ml/runs/$PREV/model.zip" >&2; exit 1; }
            train "$NAME" "$PREV" "${BATCH:-CombatLabPartyA.txt}" "${ENVS:-240}" "${NSTEPS:-64}" 60 || { stop_fleet; exit 1; }
            rotate "$NAME" train
            ;;
        evale)
            : > "results-$NAME.txt"
            bars14 "$NAME"
            rotate "$NAME" bars
            party_bars "$NAME"
            rotate "$NAME" party
            "$PY" party_report.py "$NAME" 2>&1 | tee "party-$NAME.txt"
            trace_party "$NAME"
            ;;
        stop)
            stop_fleet
            ;;
        *)
            echo "party4: unknown stage $stage" >&2
            ;;
    esac
done

say "results"
for f in results-controls.txt results-t-party-a.txt results-t-party-b.txt results-t-party-c.txt results-t-party-d.txt "results-$NAME.txt"; do [ -f "$f" ] && { echo "--- $f"; cat "$f"; }; done
say "done"
