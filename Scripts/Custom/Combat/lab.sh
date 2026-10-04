#!/usr/bin/env bash
#
# Stop, build, start, and talk to the shard.
#
# The dance is fiddly enough to get wrong by hand, and getting it wrong is
# expensive: the running shard holds the root Scripts.dll open, so a build that
# looks successful can leave the old assembly in place and every result that
# follows describes code that is no longer on disk. That happened once already.
#
# Usage:
#   lab.sh stop              graceful shutdown through the control channel
#   lab.sh build             stop, build, report
#   lab.sh start             start detached, wait for the control channel
#   lab.sh cycle             stop, build, start
#   lab.sh say <command...>  append a control command and print the reply
#   lab.sh tail [n]          last n lines of the control reply log
set -u

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
CTL="$ROOT/Logs/CombatLab/control.txt"
OUT="$CTL.out"

# PIDs of ServUO processes running out of THIS directory, one per line.
#
# Scoped on purpose, and it matters more than it looks: an isolated lab copy is
# the whole reason two shards exist at once, and both the liveness test and the
# force-kill below used to match on image name alone. Either would have reached
# across and killed the other checkout's shard -- the liveness test by reporting
# a lab that was never up as running, the kill by simply destroying it.
mine() {
    powershell -NoProfile -Command "
        Get-CimInstance Win32_Process -Filter \"Name='ServUO.exe'\" |
            Where-Object { \$_.ExecutablePath -and (Split-Path \$_.ExecutablePath -Parent) -eq '$(cygpath -w "$ROOT" 2>/dev/null || echo "$ROOT")' } |
            ForEach-Object { \$_.ProcessId }" 2>/dev/null | tr -d '
'
}

stop() {
    if [ -z "$(mine)" ]; then
        echo "stop: not running"
        return 0
    fi

    # Through the control channel first. Core.Kill(false) exits without saving,
    # which is what we want: a lab session has nothing in the world worth keeping
    # and the save is the part that hangs.
    [ -f "$CTL" ] && printf 'quit\n' >> "$CTL"

    for _ in $(seq 1 15); do
        sleep 1
        [ -z "$(mine)" ] && { echo "stop: exited"; return 0; }
    done

    # It lingers on the console read that follows shutdown when stdin is not a
    # terminal. By this point it has released the assembly, so this is safe.
    echo "stop: forcing"
    for pid in $(mine); do
        powershell -NoProfile -Command "Stop-Process -Id $pid -Force" >/dev/null 2>&1
    done
    sleep 2
}

build() {
    stop
    ( cd "$ROOT" && dotnet build ServUO.sln -c Release -v q 2>&1 | tail -6 )
}

start() {
    # Clear the channel before booting. LabControl marks everything already in
    # the file as consumed at startup, so a command appended during the shutdown
    # window is silently swallowed by the next boot -- the caller sees a clean
    # "start: up" and an empty reply, and assumes the batch is running when
    # nothing is. Starting from an empty file makes that impossible.
    mkdir -p "$ROOT/Logs/CombatLab"
    : > "$CTL"
    : > "$OUT"

    # Launched through Start-Process with a hidden window rather than from bash.
    # Running a console application from Git Bash always pops a console window,
    # once per start and again for every crash-restart, which is intolerable on a
    # desktop somebody is using. Stdin comes from an empty file because startup
    # asks questions -- a closed stdin makes AccountPrompt throw and the shard
    # then crash-loops -- and because a literal NUL is resolved as a relative
    # path here and raises FileNotFoundException.
    local win
    win=$(cygpath -w "$ROOT" 2>/dev/null || echo "$ROOT")
    : > "$ROOT/_lab_stdin.tmp"

    powershell -NoProfile -Command "Start-Process -FilePath '$win\ServUO.exe'         -WorkingDirectory '$win' -WindowStyle Hidden         -RedirectStandardInput '$win\_lab_stdin.tmp'         -RedirectStandardOutput '$win\Logs\boot.log'         -RedirectStandardError '$win\Logs\boot.err.log'" >/dev/null 2>&1

    for _ in $(seq 1 60); do
        sleep 1
        grep -q "control channel at" "$ROOT/Logs/boot.log" 2>/dev/null && {
            # Arena sites come from map geometry but are only populated by an
            # explicit scan, so a freshly booted shard reports zero arenas and
            # the first batch queued against it has nowhere to run.
            printf 'scan
' >> "$CTL"
            echo "start: up"
            return 0
        }
        grep -qi "failed to compile\|This exception is fatal" "$ROOT/Logs/boot.log" 2>/dev/null && {
            echo "start: FAILED"; tail -20 "$ROOT/Logs/boot.log"; return 1; }
    done

    echo "start: timed out"
    tail -20 "$ROOT/Logs/boot.log"
    return 1
}

say() {
    local before
    before=$(wc -l < "$OUT" 2>/dev/null || echo 0)
    printf '%s\n' "$*" >> "$CTL"

    # Replies are not synchronous: a batch answers immediately and then keeps
    # writing for minutes. Wait for the echo of the command, then settle.
    for _ in $(seq 1 20); do
        sleep 1
        [ "$(wc -l < "$OUT" 2>/dev/null || echo 0)" -gt "$before" ] && break
    done

    sleep 1
    tail -n +$((before + 1)) "$OUT" 2>/dev/null
}

case "${1:-}" in
    stop)  stop ;;
    build) build ;;
    start) start ;;
    cycle) build && start ;;
    say)   shift; say "$@" ;;
    tail)  tail -n "${2:-40}" "$OUT" ;;
    *)     echo "usage: lab.sh {stop|build|start|cycle|say <cmd>|tail [n]}"; exit 2 ;;
esac
