#!/usr/bin/env bash
#
# Make every lab shard run byte-identical code.
#
#   unify_labs.sh <reference-n> [targets...]     # n=1 means ServUO-lab
#
# Provisioning shards one at a time out of the working tree looked safe and was
# not: the other thread edits Scripts/Custom/Combat while the copies run, so
# eight shards provisioned over twenty minutes caught three different snapshots
# of LabBot.cs. The batch that followed read as seed variance of 155 when the
# six shards that did match each other spread only 50. An experiment cannot tell
# you that its arms were running different games.
#
# So the reference is another shard, never the working tree: a source that does
# not move while it is being read. Config is re-applied afterwards because the
# mirror overwrites it with the reference shard's own ports.
set -u
cd "$(dirname "$0")"

REF=$1
shift
TARGETS="$*"

lab_dir() { [ "$1" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$1"; }
lab_win() { [ "$1" = 1 ] && echo 'C:/localdocs/ServUO-lab' || echo "C:/localdocs/ServUO-lab$1"; }

REFU=$(lab_dir "$REF")
REFW=$(lab_win "$REF")

running=$(powershell -NoProfile -Command \
  "@(Get-CimInstance Win32_Process -Filter \"Name='ServUO.exe'\" | Where-Object { \$_.ExecutablePath -like 'C:\\localdocs\\ServUO-lab*' }).Count" \
  2>/dev/null | tr -d '\r')
if [ "${running:-0}" != "0" ]; then
    echo "unify: $running lab shard(s) still running; stop them first" >&2
    exit 1
fi

echo "reference: $REFU  ($(wc -l < "$REFU/Scripts/Custom/Combat/LabBot.cs") lines of LabBot.cs)"

for n in $TARGETS; do
    dst=$(lab_dir "$n")
    dstw=$(lab_win "$n")
    port=$([ "$n" = 1 ] && echo 2593 || echo $((2600 + n)))
    rlport=$([ "$n" = 1 ] && echo 2595 || echo $((2610 + n)))

    echo "lab$n: mirroring from lab$REF (port $port, bridge $rlport)"
    powershell -NoProfile -Command \
      "& robocopy '$REFW' '$dstw' /MIR /XD '.git' '.githooks' '.vs' 'Logs' 'bin' 'obj' 'Saves' 'Backups' 'ml' /XF 'Scripts.dll' /NFL /NDL /NJH /NP /R:1 /W:1 | Out-Null; if (\$LASTEXITCODE -ge 8) { throw 'robocopy failed' }"

    sed -i "s/^Port=.*/Port=$port/"           "$dst/Config/Server.cfg"
    sed -i "s/^Listen=.*/Listen=127.0.0.1/"   "$dst/Config/Server.cfg"
    sed -i "s/^RlPort=.*/RlPort=$rlport/"     "$dst/Config/CombatLab.cfg"
    sed -i "s/^RlEnabled=.*/RlEnabled=true/"  "$dst/Config/CombatLab.cfg"
    sed -i "s/^FastOnStartup=.*/FastOnStartup=true/" "$dst/Config/CombatLab.cfg"

    mkdir -p "$dst/Logs/CombatLab" "$dst/Saves"
    cp -r /c/localdocs/ServUO-pub57/Saves/Accounts "$dst/Saves/" 2>/dev/null || true

    echo "lab$n: building"
    out=$(cd "$dst" && dotnet build -v q --nologo 2>&1)
    echo "$out" | grep -E " error |Error\(s\)" | head -5
    echo "$out" | grep -q " 0 Error(s)" || { echo "lab$n: BUILD FAILED" >&2; exit 1; }
done

echo
echo "=== verification: every shard against the reference"
fail=0
for n in 1 2 3 4 5 6 7 8; do
    d=$(lab_dir "$n")
    [ -d "$d" ] || continue
    diffs=$(diff -rq "$REFU/Scripts/Custom" "$d/Scripts/Custom" 2>/dev/null \
            | grep -v '/bin/\|/obj/' | wc -l)
    printf "lab%-2s LabBot=%s lines  Scripts/Custom diffs=%s  port=%s rlport=%s\n" \
        "$n" "$(wc -l < "$d/Scripts/Custom/Combat/LabBot.cs")" "$diffs" \
        "$(grep '^Port=' "$d/Config/Server.cfg" | cut -d= -f2 | tr -d '\r')" \
        "$(grep '^RlPort=' "$d/Config/CombatLab.cfg" | cut -d= -f2 | tr -d '\r')"
    [ "$diffs" = "0" ] || fail=1
done

# A fingerprint of the combat sources, so a later run can prove it is measuring
# the same game these numbers came from rather than assuming it.
echo
echo "combat source fingerprint: $(cat "$REFU"/Scripts/Custom/Combat/*.cs | md5sum | cut -c1-12)"
[ "$fail" = "0" ] && echo "all shards identical" || { echo "SHARDS DIFFER" >&2; exit 1; }
