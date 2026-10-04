#!/usr/bin/env bash
#
# The archer shapes scored with the shard's own net, so a policy of an
# older protocol can sit the same exam: the lab loads policy.rlnet into
# RlNet (which reads its own width off the front of the observation) and
# runs the skirmish batch with no trainer attached. One lab per arm.
#
#   skirmish-bar.sh NAME [NAME...]        each arm on its own lab
set -u
cd "$(dirname "$0")"
R=/c/localdocs/ServUO-pub57
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }

arm() {
    local i=$1 name=$2 d start f
    d=$(lab_dir "$i")
    start=$(date +%s)
    bash "$d/Scripts/Custom/Combat/lab.sh" say net load "C:/localdocs/ServUO-pub57/ml/runs/$name/policy.rlnet" 2>&1 | tail -1 | sed "s/^/$name: /"
    bash "$d/Scripts/Custom/Combat/lab.sh" say set fast max >/dev/null 2>&1
    bash "$d/Scripts/Custom/Combat/lab.sh" say set concurrency 40 >/dev/null 2>&1
    bash "$d/Scripts/Custom/Combat/lab.sh" say batch Config/CombatLabSkirmish.txt 2>&1 | tail -1 | sed "s/^/$name: /"
    # The batch is 1-2k trials at the fast clock: wait for the summary.
    for _ in $(seq 1 240); do
        sleep 15
        f=$(ls -t "$d"/Logs/CombatLab/*-summary.csv 2>/dev/null | head -1)
        [ -n "$f" ] && [ "$(date -r "$f" +%s)" -ge "$start" ] && break
        f=""
    done
    bash "$d/Scripts/Custom/Combat/lab.sh" say abort >/dev/null 2>&1
    if [ -z "$f" ]; then
        echo "$name: no summary"
        return
    fi
    cp "$f" "skirmish-$name-summary.csv"
    awk -F, -v n="$name" 'NR>1 {w+=$9; l+=$10; t+=$11}
        END {printf "%-14s %5d W %5d L %5d T  (%.0f%% won, %.0f%% lost)\n", n, w, l, t, 100*w/(w+l+t+0.0001), 100*l/(w+l+t+0.0001)}' "$f"
    # Per shape, so the archer lines can be read apart from the melee ones.
    awk -F, -v n="$name" 'NR>1 {g=$1; W[g]+=$9; L[g]+=$10; T[g]+=$11}
        END {for (g in W) printf "  %-14s %-18s %4d W %4d L %4d T\n", n, g, W[g], L[g], T[g]}' "$f" | sort -k2
}

i=0
pids=""
for name in "$@"; do
    i=$((i + 1))
    arm "$i" "$name" &
    pids="$pids $!"
done
for p in $pids; do wait "$p"; done
