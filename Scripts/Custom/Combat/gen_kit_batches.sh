#!/usr/bin/env bash
#
# Derive a kit's four batch files from the halberd ones.
#
#   gen_kit_batches.sh <Name> <template> <demo-tactic> <control-tactic>
#   gen_kit_batches.sh Archer gm-archer rl-demo-archer duel-archer
#
# Demo, pre-train, eval and scripted control, each the halberd batch with the
# body -- and where it applies the tactic -- swapped. Deriving rather than
# writing them keeps the foe list, the interleaving and the repeat counts
# identical across kits, so a score in one body is comparable line for line with
# a score in another.
#
# Written into every shard and the working tree. A shard reads a batch file only
# when it is queued, so this is safe while a run is in flight; unify_labs.sh
# mirrors Config from lab1, so lab1 must have them or the next unify deletes them.
set -eu

NAME=$1; TEMPLATE=$2; DEMO=$3; CONTROL=$4

for root in /c/localdocs/ServUO-pub57 /c/localdocs/ServUO-lab /c/localdocs/ServUO-lab{2,3,4,5,6,7,8}; do
    c="$root/Config"
    [ -f "$c/CombatLabHalberdEvalAll.txt" ] || { echo "skip $root (no halberd batches)"; continue; }

    swap="s/template=gm-halberd /template=$TEMPLATE /"
    note="1s/.*/# $NAME kit ($TEMPLATE), derived from the halberd batch of the same name by gen_kit_batches.sh./"

    sed -e "$note" -e "$swap" -e "s/tactic=rl-demo-melee/tactic=$DEMO/" \
        "$c/CombatLabHalberdDemoAll.txt"     > "$c/CombatLab${NAME}DemoAll.txt"
    sed -e "$note" -e "$swap" \
        "$c/CombatLabHalberdPretrainAll.txt" > "$c/CombatLab${NAME}PretrainAll.txt"
    sed -e "$note" -e "$swap" \
        "$c/CombatLabHalberdEvalAll.txt"     > "$c/CombatLab${NAME}EvalAll.txt"
    sed -e "$note" -e "$swap" -e "s/tactic=rl /tactic=$CONTROL /" \
        "$c/CombatLabHalberdEvalAll.txt"     > "$c/CombatLab${NAME}EvalAllControl.txt"
done

c=/c/localdocs/ServUO-lab/Config
for f in DemoAll PretrainAll EvalAll EvalAllControl; do
    p="$c/CombatLab${NAME}$f.txt"
    printf '%-42s %6s trials  %s\n' "$(basename "$p")" "$(grep -c '^trial' "$p")" \
        "$(grep '^trial' "$p" | head -1 | cut -d' ' -f3-4)"
done
echo "stray halberd lines: $(cat "$c"/CombatLab${NAME}*.txt | grep -c 'template=gm-halberd ' || true)"
