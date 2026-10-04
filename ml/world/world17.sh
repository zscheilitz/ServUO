#!/usr/bin/env bash
#
# Protocol 17, stage one: the arena and the party under the motive as an
# input. Lab1 is the reference (prep-lab1-arena.sh); the fleet is unified
# from it.
#
#   world17.sh [stages]      stages default: fleet control a evala export
#
#   fleet     unify labs 2-8 from lab1, boot all eight
#   control   t-field-b grown onto 17 (0.5/0.5 dealt, no clock) on the
#             fourteen duel bars: the line the new run is read against
#   a         t-world-a: t-field-b continued on the world-A batch, the
#             motives dealt, the clock at 0.3
#   evala     the fourteen duel bars, the party bars argmax and sampled,
#             the motive ladder (two bodies at 1/0, 0/1 and 0.7/0.3)
#   bars      the fourteen duel bars alone; ladder: the motive ladder alone
#   export    policy.rlnet for the shard's in-process net
#   stop      stop the fleet
set -u
cd "$(dirname "$0")"
HERE=$PWD
say() { printf '\n=== %s  [%s]\n' "$*" "$(date +%H:%M)"; }
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_port() { [ "$1" = 1 ] && echo 2595 || echo "$((2610 + $1))"; }
TREE=/c/localdocs/ServUO-pub57
PY=$TREE/ml/.venv/Scripts/python.exe
PARTY=$TREE/ml/party
PREV=${PREV:-t-field-b}
NAME=${NAME:-t-world-a}
STEPS=${STEPS:-20000000}
DEAL=${DEAL:-"1/0:2,0/1:2,0.7/0.3:2,0.5/0.5:2,0.3/0.7:1,0.2/0.8:1"}
TIMECOST=${TIMECOST:-0.3}
KITS14="Mage MageStr MedMage Halberd Archer OpenHalberd OpenArcher OpenMageStr OpenSword OpenMace OpenAll OpenDumpStr OpenDumpDex OpenDumpInt"
STAGES=${*:-"fleet control a evala export"}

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
        grep -qE '^steps +[1-9]' "$PARTY/train-$name.out" 2>/dev/null && return 0
        grep -qE 'Traceback' "$PARTY/train-$name.out" 2>/dev/null && return 1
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
        # wins, losses, timeouts of the batch: columns 9, 10, 11 of the summary.
        printf '%-18s %5s W %5s L %5s T  of %s\n' "$tag" \
            "$(awk -F, 'NR>1 {w+=$9} END {print w+0}' "$f")" \
            "$(awk -F, 'NR>1 {l+=$10} END {print l+0}' "$f")" \
            "$(awk -F, 'NR>1 {t+=$11} END {print t+0}' "$f")" \
            "$(awk -F, 'NR>1 {n+=$8} END {print n+0}' "$f")" >> "$RESULTS"
        cp -f "$f" "summary-$tag.csv"
    else
        printf '%-18s no summary\n' "$tag" >> "$RESULTS"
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
    say "train $name from $prev on $batch (envs $envs, n-steps $nsteps, concurrency $conc; deal $DEAL, clock $TIMECOST)"
    set_concurrency "$conc"
    KITS=" " NUM_ENVS=$envs EXTRA="--n-steps $nsteps --motive-deal $DEAL --time-cost $TIMECOST ${TRAIN_EXTRA:-}" \
    INIT=ml/runs/$prev/model NET_ARCH=128,128 WARMUP=0 \
        bash "$PARTY/multi_arm.sh" "$name" "$STEPS" "$batch" > "$name.out" 2>&1 &
    local arm=$!
    if ! watch_start "$name"; then
        echo "world17: $name never took a step; stopping" >&2
        kill $arm 2>/dev/null
        powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='python.exe'\" | Where-Object { \$_.CommandLine -like '*train_ppo.py*' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force }" >/dev/null 2>&1
        return 1
    fi
    wait $arm
    grep -E 'grown|reset action|^steps' "$PARTY/train-$name.out" | tail -3
    [ -f "$TREE/ml/runs/$name/model.zip" ] || { echo "world17: $name wrote no model; stopping" >&2; return 1; }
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
}

# The archer shapes (protocol 18): bows against heavy melee, bows with a
# line to hold against creatures, and a lone archer against a four. One
# batch, split across the fleet by the groups the generator wrote.
skirmish_bars() {
    local name=$1
    say "skirmish bars: $name (argmax, then sampled at skill 10)"
    RESULTS="results-$name.txt"
    set_concurrency 40
    fleet_jobs eval_one         "skirmish|CombatLabSkirmish.txt|$name|60|"         "skirmish-s10|CombatLabSkirmish.txt|$name|60|--skill 10"
    set_concurrency 60
}

# Both arms in one round on fresh arena labs, so the comparison is not
# across rounds: four jobs, four labs, at once.
skirmish_pair() {
    local a=$1 b=$2
    say "skirmish bars: $a against $b, one round"
    RESULTS="results-skirmish.txt"
    : > "$RESULTS"
    set_concurrency 40
    fleet_jobs eval_one         "$a|CombatLabSkirmish.txt|$a|60|"         "$a-s10|CombatLabSkirmish.txt|$a|60|--skill 10"         "$b|CombatLabSkirmish.txt|$b|60|"         "$b-s10|CombatLabSkirmish.txt|$b|60|--skill 10"
    set_concurrency 60
}

motive_ladder() {
    local name=$1
    say "motive ladder: $name, sampled, two bodies at 1/0, 0/1, 0.7/0.3 and the mob ladder"
    RESULTS="results-$name.txt"
    set_concurrency 60
    fleet_jobs eval_one \
        "Halberd-k1|CombatLabHalberdEvalAll.txt|$name|60|--skill 10 --motive 1/0" \
        "Halberd-s1|CombatLabHalberdEvalAll.txt|$name|60|--skill 10 --motive 0/1" \
        "Halberd-k7|CombatLabHalberdEvalAll.txt|$name|60|--skill 10 --motive 0.7/0.3" \
        "Halberd-s10|CombatLabHalberdEvalAll.txt|$name|60|--skill 10" \
        "MageStr-k1|CombatLabMageStrEvalAll.txt|$name|60|--skill 10 --motive 1/0" \
        "MageStr-s1|CombatLabMageStrEvalAll.txt|$name|60|--skill 10 --motive 0/1" \
        "MageStr-k7|CombatLabMageStrEvalAll.txt|$name|60|--skill 10 --motive 0.7/0.3" \
        "MageStr-s10|CombatLabMageStrEvalAll.txt|$name|60|--skill 10"
    fleet_jobs eval_one \
        "Mob-k1|CombatLabMobLadder.txt|$name|60|--skill 10 --motive 1/0" \
        "Mob-s1|CombatLabMobLadder.txt|$name|60|--skill 10 --motive 0/1" \
        "Mob-k7|CombatLabMobLadder.txt|$name|60|--skill 10 --motive 0.7/0.3" \
        "Mob-s10|CombatLabMobLadder.txt|$name|60|--skill 10"
}

boot_fleet() {
    local i d n crash
    bash "$PARTY/unify_labs.sh" 1 2 3 4 5 6 7 8 | tail -3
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

say "world17: $PREV -> $NAME; stages: $STAGES"
for stage in $STAGES; do
    case $stage in
        fleet)
            stop_fleet
            boot_fleet || { echo "world17: fleet failed to boot; stopping" >&2; exit 1; }
            ;;
        control)
            : > "results-$PREV-on17.txt"
            RESULTS="results-$PREV-on17.txt"
            say "control: $PREV grown onto 17 on the fourteen"
            jobs=()
            for k in $KITS14; do jobs+=("$k|CombatLab${k}EvalAll.txt|$PREV|60|"); done
            fleet_jobs eval_one "${jobs[@]}"
            rotate "$PREV" on17
            cat "$RESULTS"
            ;;
        a)
            [ -f "$TREE/ml/runs/$PREV/model.zip" ] || { echo "world17: no checkpoint at ml/runs/$PREV/model.zip" >&2; exit 1; }
            train "$NAME" "$PREV" "${BATCH:-CombatLabWorldA.txt}" "${ENVS:-240}" "${NSTEPS:-64}" 60 || { stop_fleet; exit 1; }
            rotate "$NAME" train
            ;;
        evala)
            : > "results-$NAME.txt"
            bars14 "$NAME"
            rotate "$NAME" bars
            party_bars "$NAME"
            rotate "$NAME" party
            motive_ladder "$NAME"
            rotate "$NAME" ladder
            cat "results-$NAME.txt"
            ;;
        bars)
            : > "results-$NAME.txt"
            bars14 "$NAME"
            rotate "$NAME" bars
            cat "results-$NAME.txt"
            ;;
        skirmishpair)
            skirmish_pair "$NAME" "$PREV"
            cat "results-skirmish.txt"
            ;;
        skirmish)
            RESULTS="results-$NAME.txt"
            skirmish_bars "$NAME"
            rotate "$NAME" skirmish
            cat "results-$NAME.txt"
            ;;
        ladder)
            RESULTS="results-$NAME.txt"
            motive_ladder "$NAME"
            rotate "$NAME" ladder
            cat "results-$NAME.txt"
            ;;
        export)
            ( cd "$TREE" && "$PY" ml/export_policy.py --model "ml/runs/$NAME/model" --out "ml/runs/$NAME/policy.rlnet" ) 2>&1 | tail -2
            ;;
        stop)
            stop_fleet
            ;;
        *)
            echo "world17: unknown stage $stage" >&2
            ;;
    esac
done

say "results"
for f in "results-$PREV-on17.txt" "results-$NAME.txt"; do [ -f "$f" ] && { echo "--- $f"; cat "$f"; }; done
say "done"
