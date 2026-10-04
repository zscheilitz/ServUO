#!/usr/bin/env bash
#
# The world bar on one lab carrying the live world: a policy in-process
# (RlNet) with the masks and the tilt as asked, a window of fights, the
# report. Nobody on the bridge. The window is the fights closed between
# the start and the end (the book's line count), not a clock, since the
# lab's console keeps a different clock from the shard's.
#
#   world-bar.sh TAG [MINUTES] [LAB]      env: MODEL (run name; the lab's
#   Model= is used when empty), COMPEL (on|off, default off), WEIGHT
#   (MotiveWeight, default 0), DRIVE (default: as configured)
#
# Writes report-<tag>.txt, fights-<tag>.csv, window-<tag>.txt beside itself.
set -u
R=/c/localdocs/ServUO-pub57
PY=$R/ml/.venv/Scripts/python.exe
HERE=$(cd "$(dirname "$0")" && pwd)
MIN=${2:-8}
N=${3:-1}
# One file per lab: replicas of an arm on several labs must not share a name.
TAG=${1:?tag}-lab$N
LAB=$([ "$N" = 1 ] && echo /c/localdocs/ServUO-lab || echo "/c/localdocs/ServUO-lab$N")
W="bash $R/ml/world/world.sh -d $LAB say"
MODEL=${MODEL:-}
COMPEL=${COMPEL:-off}
WEIGHT=${WEIGHT:-0}
BOOK=$LAB/Logs/RlWorld/fights.csv

echo "== $TAG on lab$N: $MIN min, compel $COMPEL, weight $WEIGHT, model ${MODEL:-as configured}  $(date +%T)"
# An absolute path: the lab resolves a relative one against its own directory and keeps the net it had.
[ -n "$MODEL" ] && $W net load "C:/localdocs/ServUO-pub57/ml/runs/$MODEL/policy.rlnet" | tail -1
$W motive compel "$COMPEL" | tail -1
$W motive weight "$WEIGHT" | tail -1
[ -n "${DRIVE:-}" ] && $W drive "$DRIVE" | tail -1
$W reset | tail -1
$W status | head -1
before=$(wc -l < "$BOOK" 2>/dev/null || echo 0)
sleep $((MIN * 60))
$W status | head -1
$W report | head -30 > "$HERE/report-$TAG.txt"
{ head -1 "$BOOK"; tail -n +$((before + 1)) "$BOOK"; } > "$HERE/fights-$TAG.csv" 2>/dev/null
"$PY" $R/ml/world/world_report.py "$HERE/fights-$TAG.csv" > "$HERE/window-$TAG.txt" 2>&1
head -24 "$HERE/window-$TAG.txt"
echo "== $TAG done $(date +%T)"
