#!/usr/bin/env bash
#
# Lab1 as a faithful copy of the live shard for the world test: the tree
# mirrored in (code, data, cache, config), the live shard's latest automatic
# backup as the world, the lab's own port and lab settings back on top, then
# a build and a start.
set -u
R=/c/localdocs/ServUO-pub57
L=/c/localdocs/ServUO-lab
# Somewhere to build and stage. A session's scratchpad by default, which
# is where this ran; override S to use it from another one.
S=${S:-/c/Users/alex/AppData/Local/Temp/claude/c--localdocs-ServUO-pub57/002277f4-a1e2-4b55-bcb6-618177395426/scratchpad/world}

echo "== stop lab1 $(date +%T)"
bash $L/Scripts/Custom/Combat/lab.sh stop 2>&1 | tail -1

echo "== mirror $(date +%T)"
# Through PowerShell: Git Bash turns /MIR into a path.
powershell -NoProfile -Command "& robocopy 'C:\localdocs\ServUO-pub57' 'C:\localdocs\ServUO-lab' /MIR /XD '.git' '.githooks' '.vs' 'Logs' 'bin' 'obj' 'Saves' 'Backups' 'ml' 'Saves.decorated' 'scratch' 'scratch2' /XF 'Scripts.dll' 'Scripts.pdb' '_lab_run.log' '_lab_run.err.log' '_lab_stdin.tmp' '_runall.out' /NFL /NDL /NJH /NP /R:1 /W:1 | Out-Null; Write-Output \"robocopy exit \$LASTEXITCODE\"" 2>&1 | tail -1

echo "== world from the live backup $(date +%T)"
rm -rf "$L/Saves"
powershell -NoProfile -Command "& robocopy 'C:\localdocs\ServUO-pub57\Backups\Automatic\Most Recent' 'C:\localdocs\ServUO-lab\Saves' /E /NFL /NDL /NJH /NP /R:1 /W:1 | Out-Null; Write-Output \"saves robocopy exit \$LASTEXITCODE\"" 2>&1 | tail -1
echo "saves: $(du -sh $L/Saves | cut -f1)"

echo "== configs $(date +%T)"
cp $S/lab1cfg/CombatLab.cfg $L/Config/CombatLab.cfg
cp $S/lab1cfg/Server.cfg $L/Config/Server.cfg

# The tree's economy config with the crews near Britain: a mining crew at
# the hills, the farm and the herd; Minoc and Yew are far from the test.
sed -e 's/^WorkEnabled=.*/WorkEnabled=true/' \
    -e 's/^Crews=.*/Crews=Britain:Ingot:4,Britain:Grain:2,Britain:Livestock:1/' \
    $R/Config/Economy.cfg > $L/Config/Economy.cfg

# The world module on at boot, the policy from the tree's runs directory.
sed -e 's/^Enabled=false/Enabled=true/' \
    -e 's#^Model=.*#Model=C:/localdocs/ServUO-pub57/ml/runs/t-field-b/policy.rlnet#' \
    $R/Config/RlWorld.cfg > $L/Config/RlWorld.cfg

grep -E "^(FastOnStartup|RlEnabled|RlPort|ControlEnabled)" $L/Config/CombatLab.cfg
grep -E "^(Enabled|Model|Drive|Flock1)" $L/Config/RlWorld.cfg
grep -E "^(Enabled)" $L/Config/LiveWorld.cfg
grep -E "^(WorkEnabled|Crews)" $L/Config/Economy.cfg

echo "== build $(date +%T)"
( cd $L && dotnet build ServUO.sln -c Release -v q --nologo 2>&1 | grep -E " error |Error\(s\)" | head -5 )

echo "== start $(date +%T)"
bash $L/Scripts/Custom/Combat/lab.sh start 2>&1 | tail -2
sleep 20
grep -E "RlNet|RlWorld|RlAggro|RlPatrols|RlFlocks|LiveWorld|xception|Error" $L/Logs/boot.log | head -30
echo "== done $(date +%T)"
