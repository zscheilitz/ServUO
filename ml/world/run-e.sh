#!/usr/bin/env bash
# The cure credit's smoke, then stage E if the credit fired and nothing threw.
set -u
cd "$(dirname "$0")"; HERE=$PWD
bash "$HERE/smoke-e.sh" > "$HERE/smoke-e.out" 2>&1
grep -E "^=== |heal credit|after a cast|cure |exceptions" "$HERE/smoke-e.out" | cut -c1-200
if grep -qE "exceptions [1-9]" "$HERE/smoke-e.out"; then echo "exceptions in the smoke; not launching"; exit 1; fi
if ! grep -qE "cures [0-9]+ landed, [1-9]" "$HERE/smoke-e.out"; then echo "no cure credited in the smoke; not launching"; exit 1; fi
bash "$HERE/stage20e.sh" > "$HERE/stage20e.out" 2>&1
grep -E "^#####|stopping|left no policy|^Mage|^Halberd|^OpenAll|^OpenDumpStr|real fights|self heals|casts on a whole|cure " "$HERE/stage20e.out" | cut -c1-170 | tail -36
