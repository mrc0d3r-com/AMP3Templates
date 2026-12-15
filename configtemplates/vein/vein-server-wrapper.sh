#!/bin/bash
# vein-server-wrapper.sh
# Wraps the native VEIN Linux server (VeinServer-Linux-Test) for AMP 3.
# Reads "stop" from stdin and sends SIGINT to the server so Unreal Engine flushes its
# logs and shuts the server down cleanly (saving the world). All arguments are passed
# straight through to VeinServer-Linux-Test and the server's stdout/stderr are inherited
# so AMP keeps receiving the server console output.

SERVER="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/VeinServer-Linux-Test"

if [[ ! -f "$SERVER" ]]; then
    echo "ERROR: VeinServer-Linux-Test not found at $SERVER" >&2
    exit 1
fi

# Enable job control for the server launch so the server keeps the default signal
# dispositions (otherwise POSIX shells start background jobs with SIGINT ignored). The
# server's stdin is explicitly set to /dev/null because AMP's stdin belongs to this
# wrapper's stop watcher.
set -m
"$SERVER" "$@" </dev/null &
SERVER_PID=$!
set +m

shopt -s nocasematch

# Watch stdin (AMP's console pipe) while the server runs. "stop" is turned into SIGINT,
# which Unreal Engine handles by flushing logs and shutting down gracefully.
STDIN_OPEN=1
while kill -0 "$SERVER_PID" 2>/dev/null; do
    if [[ $STDIN_OPEN -eq 1 ]]; then
        if IFS= read -r -t 0.5 line; then
            if [[ "$line" =~ ^[[:space:]]*stop[[:space:]]*$ ]]; then
                kill -INT "$SERVER_PID" 2>/dev/null
            fi
        else
            # A failure other than the read timeout means stdin reached EOF or broke,
            # so stop polling it to avoid spinning.
            if [[ $? -le 128 ]]; then
                STDIN_OPEN=0
            fi
        fi
    else
        sleep 0.5
    fi
done

wait "$SERVER_PID"
exit $?
