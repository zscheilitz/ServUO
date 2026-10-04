#!/usr/bin/env bash
#
# Protocol 18, the group-combat run. The user's complaint is about archers
# in the field -- walking up to a strong melee foe, stepping between shots,
# standing to shoot with the aggro on them -- so the diet moves to the
# world: six labs carry copies of the live shard with the masks off and
# twice the packs (bows on both sides, on routes that cross), and two carry
# the arena block so the duels are not forgotten. One learner on all eight.
#
#   skirmish.sh [stages]      default: prep train export
#   env: PREV (t-world-n), NAME (t-world-p), STEPS (80000000)
set -u
cd "$(dirname "$0")"; HERE=$PWD
R=/c/localdocs/ServUO-pub57
PY=$R/ml/.venv/Scripts/python.exe
PARTY=$R/ml/party
L2=/c/localdocs/ServUO-lab2
PREV=${PREV:-t-world-n}
NAME=${NAME:-t-world-p}
STEPS=${STEPS:-80000000}
DEAL="1/0:2,0/1:2,0.7/0.3:2,0.5/0.5:2,0.3/0.7:1,0.2/0.8:1"
# The world labs: masks off by default, which is how every world run so
# far was trained -- and every one of them then lost to the incumbent
# under the scaffold the shard actually runs. WEIGHT/COMPEL train in
# the configuration the net will be deployed in instead.
WEIGHT=${WEIGHT:-0}
COMPEL=${COMPEL:-false}
ARCH=${ARCH:-128,128}
ARENA=${ARENA:-"1 2"}
WORLD=${WORLD:-"3 4 5 6 7 8"}
STAGES=${*:-"prep train export"}
say() { printf '\n=== %s  [%s]\n' "$*" "$(date +%H:%M)"; }
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_win() { [ "$1" = 1 ] && echo 'C:\localdocs\ServUO-lab' || echo "C:\\localdocs\\ServUO-lab$1"; }
lab_port() { [ "$1" = 1 ] && echo 2595 || echo "$((2610 + $1))"; }

# Sixteen packs where the live shard has eight, on routes that cross each
# other round Britain, with bows on both sides: the archer shapes the world
# was not producing often enough to learn from.
packs() {
    cat <<'PACKS'
Pack1=Bloodfang warband:Orc*4+OrcishMage*2+OrcishLord*2:1380,1710;1300,1720;1220,1680;1260,1620;1298,1551
Pack2=Bloodfang archers:Orc*2+OrcishMage*3+OrcishLord:1260,1620;1220,1680;1172,1632;1298,1551
Pack3=Ratmen raiders:Ratman*4+RatmanMage*2+RatmanArcher*2:1220,1680;1172,1632;1212,1700;1232,1690
Pack4=Ratmen skirmishers:RatmanArcher*4+Ratman*2+RatmanMage*2:1212,1700;1260,1620;1220,1680;1172,1632
Pack5=Ettin camp:Ettin*3+Ogre*4+OgreLord:1298,1551
Pack6=Ogre band:Ogre*3+Ettin*2+OgreLord:1344,1520;1298,1551;1260,1620
Pack7=Bone company:Skeleton*3+SkeletalMage*2+Zombie*2+BoneKnight:1220,1680;1172,1632;1260,1620
Pack8=Lizard scouts:Lizardman*6:1344,1520;1260,1620;1172,1632
Pack9=Lizard warband:Lizardman*4+Ratman*2:1172,1632;1212,1700;1220,1680
Pack10=Grey company:warrior-mid*2+archer-mid+healer-mid:1260,1620;1220,1680;1300,1720;1380,1710
Pack11=Grey bowmen:archer-mid*3+warrior-mid+healer-mid:1220,1680;1172,1632;1260,1620;1212,1700
Pack12=Silver hand:warrior-high*2+archer-high*2+mage-high+healer-high:1298,1551;1344,1520;1260,1620
Pack13=Silver bowmen:archer-high*3+warrior-high+healer-high:1344,1520;1298,1551;1220,1680
Pack14=Wardens:warrior-high+archer-high*2+mage-high:1212,1700;1220,1680;1260,1620
Pack15=Foresters:archer-mid*2+warrior-mid*2:1172,1632;1260,1620;1344,1520
Pack16=Orc bowmen:Orc*3+OrcishMage*2:1300,1720;1212,1700;1220,1680
PackRespawnSeconds=90
PACKS
}

for stage in $STAGES; do
    case $stage in
        prep)
            say "the fleet down"
            for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
            say "lab1 from the tree (protocol 18), the arena batches with the skirmish block"
            SKIP_SMOKE=1 bash prep-lab1-arena.sh 2>&1 | grep -E "^==|Error|FAILED|skirmish|PartyA|WorldA"
            for f in $(comm -13 <(ls "$(lab_dir 1)/Config" | sort) <(ls $L2/Config | sort)); do cp "$L2/Config/$f" "$(lab_dir 1)/Config/"; done
            bash "$(lab_dir 1)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1
            say "unify 2-8 from lab1"
            bash $PARTY/unify_labs.sh 1 2 3 4 5 6 7 8 | tail -3
            say "labs $WORLD as the live world, the masks off, sixteen packs"
            for i in $WORLD; do
                d=$(lab_dir $i)
                sed -e 's/^WorkEnabled=.*/WorkEnabled=true/' -e 's/^Crews=.*/Crews=Britain:Ingot:4,Britain:Grain:2,Britain:Livestock:1/' $R/Config/Economy.cfg > "$d/Config/Economy.cfg"
                sed -e 's/^Enabled=false/Enabled=true/' -e "s#^Model=.*#Model=C:/localdocs/ServUO-pub57/ml/runs/$PREV/policy.rlnet#" \
                    -e "s/^MotiveWeight=.*/MotiveWeight=$WEIGHT/" -e "s/^Compel=.*/Compel=$COMPEL/" -e 's/^MaxDriven=.*/MaxDriven=140/' \
                    -e '/^PackRespawnSeconds=/d' $R/Config/RlWorld.cfg > "$d/Config/RlWorld.cfg"
                printf '\n# The training fleet own packs (skirmish.sh): twice the live shard,\n# bows on both sides, routes that cross.\n' >> "$d/Config/RlWorld.cfg"
                packs >> "$d/Config/RlWorld.cfg"
                sed -i 's/^Enabled=false/Enabled=true/' "$d/Config/LiveWorld.cfg"
                rm -rf "$d/Saves"
                powershell -NoProfile -Command "& robocopy 'C:\localdocs\ServUO-pub57\Backups\Automatic\Most Recent' '$(lab_win $i)\Saves' /E /NFL /NDL /NJH /NP /R:1 /W:1 | Out-Null; Write-Output \"lab$i saves robocopy exit \$LASTEXITCODE\"" 2>&1 | tail -1
                mkdir -p "$d/Logs/RlWorld"; rm -f "$d/Logs/RlWorld/fights.csv" "$d/Logs/RlWorld/packs.txt" "$d/Logs/CombatLab/rl-endings.csv"
            done
            say "boot"
            for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" start 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
            sleep 45
            for i in 1 2 3 4 5 6 7 8; do
                printf 'lab%s: ' "$i"; grep -hE "RlBridge: listening|RlWorld: rlworld on|RlPacks: .* pack|xception" "$(lab_dir $i)/Logs/boot.log" | head -3 | cut -c1-100 | tr '\n' '|'; echo
                bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say set fast max >/dev/null 2>&1
                bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say set concurrency 60 >/dev/null 2>&1
            done
            ;;
        train)
            PORTS=""; for i in 1 2 3 4 5 6 7 8; do PORTS="$PORTS${PORTS:+,}$(lab_port $i)"; done
            say "train $NAME from $PREV: $STEPS steps, the arena on $ARENA and the world on $WORLD, ports $PORTS"
            mkdir -p "$R/ml/runs/$NAME"
            ( cd $R && "$PY" -u ml/train_ppo.py --out "ml/runs/$NAME" --init "ml/runs/$PREV/model" --steps "$STEPS" \
                  --num-envs 240 --n-steps 64 --ports "$PORTS" --gamma 0.999 --seed 0 --net-arch "$ARCH" \
                  --motive-deal "$DEAL" --time-cost 0.3 ) > "$HERE/train-$NAME.out" 2>&1 &
            tpid=$!
            sleep 12
            for i in $ARENA; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" say batch Config/CombatLabWorldA.txt 2>&1 | tail -1 | sed "s/^/lab$i: /"; done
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
            echo "skirmish: unknown stage $stage" >&2
            ;;
    esac
done
say "skirmish done"
