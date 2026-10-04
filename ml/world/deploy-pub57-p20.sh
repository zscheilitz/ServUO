#!/usr/bin/env bash
#
# Put the protocol 20 build on the live shard: the tree built to a scratch
# directory, the policy under Model= checked to fit the shard (a narrower
# one loads: RlNet reads its own width off the front), the world saved
# through the control channel, the one pub57 process stopped by its path,
# the assembly copied into the root, relaunch with the console on a log.
#
#   deploy-pub57-p20.sh [model-run]     default: the Model= already in
#                                        Config/RlWorld.cfg; a run name sets it
set -u
R=/c/localdocs/ServUO-pub57
S=${S:-/c/Users/alex/AppData/Local/Temp/claude/c--localdocs-ServUO-pub57/002277f4-a1e2-4b55-bcb6-618177395426/scratchpad/world20}
CTL=$R/Logs/CombatLab/control.txt
OUT=$CTL.out
LOG=$R/Logs/world-boot.log
MODEL=${1:-}

pids() {
    powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='ServUO.exe'\" | Where-Object { \$_.ExecutablePath -eq 'C:\\localdocs\\ServUO-pub57\\ServUO.exe' } | ForEach-Object { \$_.ProcessId }" 2>/dev/null | tr -d '\r'
}

say() {
    local before=$(wc -l < "$OUT")
    printf '%s\n' "$*" >> "$CTL"
    for _ in $(seq 1 60); do
        sleep 1
        if [ "$(wc -l < "$OUT")" -gt $((before + 1)) ]; then
            tail -n +$((before + 1)) "$OUT" | grep -v '^> ' | grep -v '^[0-9:]* CombatLab| > '
            return 0
        fi
    done
    echo "(no reply)"
}

echo "== the policy $(date +%T)"
if [ -n "$MODEL" ]; then
    sed -i "s#^Model=.*#Model=ml/runs/$MODEL/policy.rlnet#" $R/Config/RlWorld.cfg
fi
P=$R/$(grep -E "^Model=" $R/Config/RlWorld.cfg | head -1 | cut -d= -f2-)
[ -f "$P" ] || { echo "no policy at $P"; exit 1; }
w=$(head -c 400 "$P" | tr -d '\0' | grep -o '"obs_dim": *[0-9]*' | grep -o '[0-9]*$')
a=$(head -c 400 "$P" | tr -d '\0' | grep -o '"action_dim": *[0-9]*' | grep -o '[0-9]*$')
echo "policy $P: $w x $a"
[ "${w:-0}" -le 237 ] && [ "${a:-0}" -le 73 ] || { echo "the policy is wider than the protocol 20 shard (237 x 73)"; exit 1; }
grep -E "^(Model|MotiveWeight|Compel|Pace)=" $R/Config/RlWorld.cfg | tr '\n' ' '; echo

echo "== build $(date +%T)"
mkdir -p "$S/build"
( cd $R && dotnet build ServUO.sln -c Release -v q --nologo -p:OutDir="$(cygpath -w $S/build)\\" 2>&1 | grep -E " error |Error\(s\)" | head -5 )
[ -f "$S/build/Scripts.dll" ] || { echo "no Scripts.dll built"; exit 1; }
ls -la --time-style=+%F_%T "$S/build/Scripts.dll"

echo "== live shard $(date +%T)"
n=$(pids | wc -l)
echo "pub57 process(es): $(pids | tr '\n' ' ') ($n)"
[ "$n" -eq 1 ] || { echo "expected exactly one pub57 process"; exit 1; }

echo "== save through the control channel $(date +%T)"
say save | tail -2

echo "== stop $(date +%T)"
say quit | tail -1
for _ in $(seq 1 30); do
    sleep 1
    [ -z "$(pids)" ] && break
done
if [ -n "$(pids)" ]; then
    echo "still up after 30 s; stopping by pid"
    for p in $(pids); do powershell -NoProfile -Command "Stop-Process -Id $p -Force" >/dev/null 2>&1; done
    sleep 2
fi
echo "stopped: $(pids | wc -l) left"

echo "== install $(date +%T)"
cp "$S/build/Scripts.dll" $R/Scripts.dll && cp "$S/build/Scripts.pdb" $R/Scripts.pdb 2>/dev/null
ls -la --time-style=+%F_%T $R/Scripts.dll

echo "== start $(date +%T)"
powershell -NoProfile -Command "Start-Process 'C:\\localdocs\\ServUO-pub57\\ServUO.exe' -WorkingDirectory 'C:\\localdocs\\ServUO-pub57' -RedirectStandardOutput 'C:\\localdocs\\ServUO-pub57\\Logs\\world-boot.log' -RedirectStandardError 'C:\\localdocs\\ServUO-pub57\\Logs\\world-boot.err.log' -PassThru | ForEach-Object { \$_.Id }"
for _ in $(seq 1 90); do
    sleep 2
    grep -q "RlWorld: rlworld on" $LOG 2>/dev/null && break
done
grep -E "RlNet|RlWorld: rlworld|RlAggro|RlPacks|LiveWorld: on|RlBridge: listening|xception|fatal" $LOG | head -12 | cut -c1-200
grep -c "Errors\|error CS" $LOG

echo "== status $(date +%T)"
sleep 8
bash $R/ml/world/world.sh -d $R say status
bash $R/ml/world/world.sh -d $R say path
bash $R/ml/world/world.sh -d $R say path 5266,1690 5273,1676 | cut -c1-200
echo "== done $(date +%T)"
