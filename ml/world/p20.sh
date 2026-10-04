#!/usr/bin/env bash
#
# Protocol 20, one stage of the group-combat run (p19.sh with the slot verbs):
# the ledger, the twelve heal-ally verbs (three on the worst-hurt, nine on a
# named slot), the world's own motive deal, and the packs in one region a lab --
# six labs
# carry copies of the live shard with the masks off, eight packs each at
# the live density, and two carry the arena block so the duels are not
# forgotten. One learner on all eight.
#
#   p20.sh [stages]      default: prep train export
#   env: PREV (t-world-19b), NAME (t-world-20a), STEPS (80000000), ARCH
#   (128,128), NEWLOGIT (9: the prior of a verb the checkpoint lacks, where
#   protocol 16's verbs sit), ROSTER (a|b|c, packs19.sh), REGIONS
#   ("lab:region ..."), WEIGHT/COMPEL (the scaffold, off)
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57
PY=$R/ml/.venv/Scripts/python.exe
PARTY=$R/ml/party
L2=/c/localdocs/ServUO-lab2
PREV=${PREV:-t-world-19b}
NAME=${NAME:-t-world-20a}
STEPS=${STEPS:-80000000}
DEAL="1/0:2,0/1:2,0.7/0.3:2,0.5/0.5:2,0.3/0.7:1,0.2/0.8:1"
WEIGHT=${WEIGHT:-0}
COMPEL=${COMPEL:-false}
ARCH=${ARCH:-128,128}
NEWLOGIT=${NEWLOGIT:-9}
ROSTER=${ROSTER:-a}
ARENA=${ARENA:-"1 2"}
# The arena batch, one for every arena lab (ARENA_BATCH) or per lab
# (ARENA_BATCHES="3:Config/CombatLabMulti18Mixed.txt 4:..."): the duel
# batch beside the world one, since WorldA is mobs and parties and the
# nine bars are duels nobody trained (20b: Halberd 482 of 1500).
ARENA_BATCH=${ARENA_BATCH:-Config/CombatLabWorldA.txt}
ARENA_BATCHES=${ARENA_BATCHES:-}
batch_for() { local kv; for kv in $ARENA_BATCHES; do [ "${kv%%:*}" = "$1" ] && { echo "${kv#*:}"; return; }; done; echo "$ARENA_BATCH"; }
REGIONS=${REGIONS:-"3:britain 4:yew 5:minoc 6:cove 7:vesper 8:trinsic"}
STAGES=${*:-"prep train export"}
say() { printf '\n=== %s  [%s]\n' "$*" "$(date +%H:%M)"; }
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_win() { [ "$1" = 1 ] && echo 'C:\localdocs\ServUO-lab' || echo "C:\\localdocs\\ServUO-lab$1"; }
lab_port() { [ "$1" = 1 ] && echo 2595 || echo "$((2610 + $1))"; }
# shellcheck source=packs19.sh
source "$HERE/packs19.sh"
WORLD=""
for e in $REGIONS; do WORLD="$WORLD ${e%%:*}"; done

for stage in $STAGES; do
    case $stage in
        prep)
            say "the fleet down"
            for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
            say "lab1 from the tree (protocol 20), the arena batches with the skirmish block"
            SKIP_SMOKE=1 bash $R/ml/world/prep-lab1-arena.sh 2>&1 | grep -E "^==|Error|FAILED|skirmish|PartyA|WorldA"
            for f in $(comm -13 <(ls "$(lab_dir 1)/Config" | sort) <(ls $L2/Config | sort)); do cp "$L2/Config/$f" "$(lab_dir 1)/Config/"; done
            bash "$(lab_dir 1)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1
            say "unify 2-8 from lab1"
            bash $PARTY/unify_labs.sh 1 2 3 4 5 6 7 8 | tail -3
            say "labs$WORLD as the live world, the masks off, the deal on, eight packs each: $REGIONS (roster $ROSTER)"
            for e in $REGIONS; do
                i=${e%%:*}; region=${e#*:}
                d=$(lab_dir $i)
                sed -e 's/^WorkEnabled=.*/WorkEnabled=true/' -e 's/^Crews=.*/Crews=Britain:Ingot:4,Britain:Grain:2,Britain:Livestock:1/' $R/Config/Economy.cfg > "$d/Config/Economy.cfg"
                sed -e 's/^Enabled=false/Enabled=true/' -e "s#^Model=.*#Model=C:/localdocs/ServUO-pub57/ml/runs/$PREV/policy.rlnet#" \
                    -e "s/^MotiveWeight=.*/MotiveWeight=$WEIGHT/" -e "s/^Compel=.*/Compel=$COMPEL/" -e 's/^MaxDriven=.*/MaxDriven=140/' \
                    -e '/^PackRespawnSeconds=/d' -e '/^MotiveDeal=/d' $R/Config/RlWorld.cfg > "$d/Config/RlWorld.cfg"
                printf '\n# The training fleet (p20.sh): the motive dealt per body, and the packs of one region.\nMotiveDeal=%s\n' "$DEAL" >> "$d/Config/RlWorld.cfg"
                packs "$region" "$ROSTER" >> "$d/Config/RlWorld.cfg"
                sed -i 's/^Enabled=false/Enabled=true/' "$d/Config/LiveWorld.cfg"
                rm -rf "$d/Saves"
                powershell -NoProfile -Command "& robocopy 'C:\localdocs\ServUO-pub57\Backups\Automatic\Most Recent' '$(lab_win $i)\Saves' /E /NFL /NDL /NJH /NP /R:1 /W:1 | Out-Null; Write-Output \"lab$i saves robocopy exit \$LASTEXITCODE\"" 2>&1 | tail -1
                mkdir -p "$d/Logs/RlWorld"; rm -f "$d/Logs/RlWorld/fights.csv" "$d/Logs/RlWorld/packs.txt" "$d/Logs/CombatLab/rl-endings.csv"
                echo "lab$i $region: $(grep -c '^Pack[0-9]*=' "$d/Config/RlWorld.cfg") packs"
            done
            say "boot"
            for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" start 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
            sleep 45
            for i in 1 2 3 4 5 6 7 8; do
                printf 'lab%s: ' "$i"; grep -hE "RlBridge: listening|RlWorld: rlworld on|xception" "$(lab_dir $i)/Logs/boot.log" | head -3 | cut -c1-100 | tr '\n' '|'; echo
                grep -h "RlPacks: route\|not open ground\|RlPacks: .*unknown\|RlPacks: .*no such" "$(lab_dir $i)/Logs/boot.log" | head -4 | sed "s/^/  lab$i: /"
                bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say set fast max >/dev/null 2>&1
                bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say set concurrency 60 >/dev/null 2>&1
            done
            for e in $REGIONS; do
                i=${e%%:*}
                printf 'lab%s: ' "$i"; bash $R/ml/world/world.sh -d "$(lab_dir $i)" say packs 2>&1 | grep -ciE "pack|route" | sed 's/$/ pack lines; /' | tr -d '
'; bash $R/ml/world/world.sh -d "$(lab_dir $i)" say status 2>&1 | head -1 | cut -c1-110
            done
            ;;
        train)
            PORTS=""; for i in 1 2 3 4 5 6 7 8; do PORTS="$PORTS${PORTS:+,}$(lab_port $i)"; done
            say "train $NAME from $PREV: $STEPS steps, the arena on $ARENA and the world on$WORLD, ports $PORTS"
            mkdir -p "$R/ml/runs/$NAME"
            ( cd $R && "$PY" -u ml/train_ppo.py --out "ml/runs/$NAME" --init "ml/runs/$PREV/model" --steps "$STEPS" \
                  --num-envs 240 --n-steps 64 --ports "$PORTS" --gamma 0.999 --seed 0 --net-arch "$ARCH" \
                  --new-action-logit "$NEWLOGIT" --motive-deal "$DEAL" --time-cost 0.3 ) > "$HERE/train-$NAME.out" 2>&1 &
            tpid=$!
            sleep 12
            for i in $ARENA; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say batch "$(batch_for $i)" 2>&1 | tail -1 | sed "s|^|lab$i: $(batch_for $i): |"; done
            start=$(date +%s)
            while kill -0 "$tpid" 2>/dev/null; do
                sleep 300
                echo "--- $(( ($(date +%s) - start) / 60 )) min: $(grep -E '^steps' "$HERE/train-$NAME.out" | tail -1 | cut -c1-100)"
                grep -qE 'Traceback' "$HERE/train-$NAME.out" && { echo "trainer died:"; grep -B2 -A8 Traceback "$HERE/train-$NAME.out" | tail -12; break; }
            done
            wait $tpid 2>/dev/null
            for i in $ARENA; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say abort >/dev/null 2>&1; done
            tail -2 "$HERE/train-$NAME.out"
            ls -la "$R/ml/runs/$NAME/"
            ;;
        export)
            ( cd $R && "$PY" ml/export_policy.py --model "ml/runs/$NAME/model" --out "ml/runs/$NAME/policy.rlnet" ) 2>&1 | tail -1
            ;;
        *)
            echo "p20: unknown stage $stage" >&2
            ;;
    esac
done
say "p20 $NAME done"
