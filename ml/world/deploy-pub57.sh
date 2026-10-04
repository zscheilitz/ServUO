#!/usr/bin/env bash
#
# Put the world module on the live shard: build the tree to a scratch
# directory, save the world through the control channel, stop the one pub57
# process by its path, copy the assembly into the root, relaunch with the
# console on a log, wait for the module to come up, deploy the crews.
set -u
R=/c/localdocs/ServUO-pub57
# Somewhere to build and stage. A session's scratchpad by default, which
# is where this ran; override S to use it from another one.
S=${S:-/c/Users/alex/AppData/Local/Temp/claude/c--localdocs-ServUO-pub57/002277f4-a1e2-4b55-bcb6-618177395426/scratchpad/world}
BUILD="$(cygpath -w $S/world/build 2>/dev/null || echo "$S/build")"
CTL=$R/Logs/CombatLab/control.txt
OUT=$CTL.out
LOG=$R/Logs/world-boot.log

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

echo "== build $(date +%T)"
( cd $R && dotnet build ServUO.sln -c Release -v q --nologo -p:OutDir="$(cygpath -w $S/build)\\" 2>&1 | grep -E " error |Error\(s\)" | head -5 )
[ -f "$S/build/Scripts.dll" ] || { echo "no Scripts.dll built"; exit 1; }

echo "== live shard $(date +%T)"
n=$(pids | wc -l)
echo "pub57 process(es): $(pids | tr '\n' ' ') ($n)"
[ "$n" -eq 1 ] || { echo "expected exactly one pub57 process"; exit 1; }
ls -la --time-style=+%F_%T $R/Saves/Mobiles/Mobiles.bin | awk '{print "last save:", $6}'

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
grep -E "RlNet|RlWorld: rlworld|RlAggro|LiveWorld: on|RlBridge: listening|xception|fatal" $LOG | head -12
grep -c "Errors\|error CS" $LOG

echo "== crews $(date +%T)"
sleep 8
say econ deploy | tail -3

echo "== status $(date +%T)"
bash $S/world.sh -d $R say status
echo "== done $(date +%T)"
