#!/usr/bin/env bash
# The field arms, one after another on lab1. Outputs beside this file.
set -u
cd "$(dirname "$0")"
secs=${SECS:-300}
for spec in "control 3" "policy 3" "policy-foes 3" "foes-only 3" "kit 6" "policy 6" "policy-foes 6"; do
    set -- $spec
    echo "=============== $1 flock $2 $(date +%H:%M:%S)"
    bash field.sh "$1" "$secs" "$2" 2>&1 | grep -v "^field: on" | tail -12
done
echo "=============== chain done $(date +%H:%M:%S)"
