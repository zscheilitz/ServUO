#!/usr/bin/env bash
#
# Protocol 17, stage two: the labs as copies of the live world. Lab1 gets
# the live shard's latest automatic backup as its world, LiveWorld on, the
# world module on with the policy under test, the packs on the roads and
# the masks off (Compel=false, MotiveWeight=0); the others are mirrored
# from it (unify) and given the same world. Every fight the world opens is
# an episode for a trainer on the eight bridges.
#
#   prep-world-fleet.sh [labs]        default: 1 2 3 4 5 6 7 8
#
# env: MODEL (the exported policy for the in-process net; default
# t-world-a), FAST (FastOnStartup, default true)
set -u
R=/c/localdocs/ServUO-pub57
# Somewhere to build and stage. A session's scratchpad by default, which
# is where this ran; override S to use it from another one.
S=${S:-/c/Users/alex/AppData/Local/Temp/claude/c--localdocs-ServUO-pub57/002277f4-a1e2-4b55-bcb6-618177395426/scratchpad}
PARTY=$R/ml/party
MODEL=${MODEL:-t-world-a}
FAST=${FAST:-true}
LABS=${*:-"1 2 3 4 5 6 7 8"}
lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_win() { [ "$1" = 1 ] && echo 'C:\localdocs\ServUO-lab' || echo "C:\\localdocs\\ServUO-lab$1"; }

echo "== stop the fleet $(date +%T)"
for i in 1 2 3 4 5 6 7 8; do bash "$(lab_dir $i)/Scripts/Custom/Combat/lab.sh" stop 2>&1 | tail -1; done
sleep 3

L=$(lab_dir 1)
echo "== lab1 configs for the world $(date +%T)"
# The economy's crews near Britain, as the live shard has them.
sed -e 's/^WorkEnabled=.*/WorkEnabled=true/' \
    -e 's/^Crews=.*/Crews=Britain:Ingot:4,Britain:Grain:2,Britain:Livestock:1/' \
    $R/Config/Economy.cfg > $L/Config/Economy.cfg
# The world module on, the policy under test, the masks off.
sed -e 's/^Enabled=false/Enabled=true/' \
    -e "s#^Model=.*#Model=C:/localdocs/ServUO-pub57/ml/runs/$MODEL/policy.rlnet#" \
    -e 's/^MotiveWeight=.*/MotiveWeight=0/' \
    -e 's/^Compel=.*/Compel=false/' \
    $R/Config/RlWorld.cfg > $L/Config/RlWorld.cfg
grep -q '^Compel=' $L/Config/RlWorld.cfg || echo "Compel=false" >> $L/Config/RlWorld.cfg
sed -i 's/^Enabled=false/Enabled=true/' $L/Config/LiveWorld.cfg
sed -i "s/^FastOnStartup=.*/FastOnStartup=$FAST/" $L/Config/CombatLab.cfg
grep -E "^(Enabled|Model|Drive|MotiveWeight|Compel|MaxDriven)" $L/Config/RlWorld.cfg | tr '\n' ' '; echo
grep -E "^(Enabled)" $L/Config/LiveWorld.cfg; grep -E "^(FastOnStartup|RlPort)" $L/Config/CombatLab.cfg | tr '\n' ' '; echo

echo "== unify the code from lab1 $(date +%T)"
others=""
for i in $LABS; do [ "$i" != 1 ] && others="$others $i"; done
if [ -n "$others" ]; then
    bash $PARTY/unify_labs.sh 1 $others | tail -4
fi

echo "== the live world into every lab $(date +%T)"
for i in $LABS; do
    d=$(lab_dir $i)
    rm -rf "$d/Saves"
    powershell -NoProfile -Command "& robocopy 'C:\localdocs\ServUO-pub57\Backups\Automatic\Most Recent' '$(lab_win $i)\Saves' /E /NFL /NDL /NJH /NP /R:1 /W:1 | Out-Null; Write-Output \"lab$i saves robocopy exit \$LASTEXITCODE\"" 2>&1 | tail -1
    # unify re-applies FastOnStartup=true; the world wants what was asked.
    sed -i "s/^FastOnStartup=.*/FastOnStartup=$FAST/" "$d/Config/CombatLab.cfg"
    mkdir -p "$d/Logs/RlWorld"
    rm -f "$d/Logs/RlWorld/fights.csv" "$d/Logs/RlWorld/packs.txt" "$d/Logs/CombatLab/rl-endings.csv"
done

echo "== start $(date +%T)"
for i in $LABS; do
    d=$(lab_dir $i)
    bash "$d/Scripts/Custom/Combat/lab.sh" start 2>&1 | tail -1 | sed "s/^/lab$i: /"
done
sleep 40
for i in $LABS; do
    d=$(lab_dir $i)
    printf 'lab%s: ' "$i"
    grep -hE "RlBridge: listening|RlNet: loaded|RlWorld: on|LiveWorld: on|xception" "$d/Logs/boot.log" | head -5 | tr '\n' '|'
    echo
done
echo "== done $(date +%T)"
