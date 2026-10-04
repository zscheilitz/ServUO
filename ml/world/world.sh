#!/usr/bin/env bash
#
# Talk to a shard's RlWorld control file and print the reply.
#
#   world.sh [-d shard_dir] say <verb...>     append a line, wait for its reply
#   world.sh [-d shard_dir] tail [n]          last n lines of the reply log
#
# Default shard: the lab (C:\localdocs\ServUO-lab). -d C:/localdocs/ServUO-pub57 for the live one.
set -u
DIR=/c/localdocs/ServUO-lab

if [ "${1:-}" = "-d" ]; then
    DIR=$2; shift 2
fi

CTL="$DIR/Logs/RlWorld/control.txt"
OUT="$CTL.out"
cmd=${1:-tail}; shift || true

case "$cmd" in
    say)
        mkdir -p "$(dirname "$CTL")"
        touch "$OUT"
        before=$(wc -l < "$OUT")
        printf '%s\n' "$*" >> "$CTL"
        # Wait for the echo of the command and at least one line after it.
        for _ in $(seq 1 100); do
            sleep 0.2
            now=$(wc -l < "$OUT")
            if [ "$now" -gt $((before + 1)) ]; then
                # settle: one more poll for multi-line replies
                sleep 0.4
                now=$(wc -l < "$OUT")
                tail -n $((now - before)) "$OUT" | grep -v '^> ' | sed 's/^[0-9:]* RlWorld| //'
                exit 0
            fi
        done
        echo "(no reply in 20 s)"
        tail -n 3 "$OUT"
        ;;
    tail)
        tail -n "${1:-20}" "$OUT"
        ;;
    *)
        echo "usage: world.sh [-d dir] say <verb...> | tail [n]" >&2
        exit 2
        ;;
esac
