#!/bin/bash
# miscreated-server-wrapper.sh
# Wraps the Miscreated dedicated server (run via Wine + Xvfb on Linux) for AMP 3.
# Reads "stop" from stdin and sends the clean shutdown command "do_shutdown 60" to the
# server's built-in HTTP RCON (XML-RPC on 127.0.0.1, game port + 4): challenge ->
# authenticate <md5(challenge:http_password)> -> do_shutdown 60, all on one keep-alive
# connection. The server announces the shutdown, kicks players and exits cleanly.
# The RCON password is read from "http_password" in hosting.cfg (server directory) and
# the RCON port is derived from -sv_port (port + 4).
#
# Optional debug logging (disabled by default): set MISCREATED_WRAPPER_LOG=1.

SERVER_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
HOSTING_CFG="$SERVER_DIR/hosting.cfg"
SHUTDOWN_SECONDS=60
SHUTDOWN_RETRY_WINDOW=60
SHUTDOWN_RETRY_DELAY=5

debug() {
    if [[ "${MISCREATED_WRAPPER_LOG:-}" == "1" || "${MISCREATED_WRAPPER_LOG:-}" == "true" ]]; then
        echo "[miscreated-wrapper] $*" >&2
    fi
}

# Find -sv_port <n> (or -sv_port=<n>) in the arguments passed through by AMP.
find_sv_port() {
    local prev="" arg val
    for arg in "$@"; do
        if [[ "$prev" == "-sv_port" || "$prev" == "--sv_port" ]]; then
            if [[ "$arg" =~ ^[0-9]+$ ]]; then
                echo "$arg"
                return 0
            fi
        fi
        case "$arg" in
            -sv_port=*|--sv_port=*)
                val="${arg#*=}"
                if [[ "$val" =~ ^[0-9]+$ ]]; then
                    echo "$val"
                    return 0
                fi
                ;;
        esac
        prev="$arg"
    done
    echo 64090
}

# Read http_password from hosting.cfg (last matching line, quotes stripped).
read_rcon_password() {
    local value
    [[ -f "$HOSTING_CFG" ]] || { echo ""; return 0; }
    value="$(grep -i '^[[:space:]]*http_password[[:space:]]*=' "$HOSTING_CFG" 2>/dev/null | tail -n 1 | \
        sed -e 's/^[^=]*=[[:space:]]*//' -e 's/\r$//' -e 's/[[:space:]]*$//')"
    if [[ "$value" == \"*\" ]]; then
        value="${value#\"}"
        value="${value%\"}"
    fi
    echo "$value"
}

# Send one XML-RPC request on the already-open connection (fd 3) and print the response body.
rpc_request() {
    local body="$1" len line cl
    len=${#body}
    printf 'POST /rpc2 HTTP/1.1\r\nHost: 127.0.0.1:%s\r\nContent-Type: text/xml\r\nContent-Length: %d\r\nConnection: keep-alive\r\n\r\n%s' \
        "$RCON_PORT" "$len" "$body" >&3 || return 1
    cl=0
    while IFS= read -r line <&3; do
        line="${line%$'\r'}"
        [[ -z "$line" ]] && break
        case "$line" in
            [Cc]ontent-[Ll]ength:*)
                cl="${line#*:}"
                cl="${cl//[^0-9]/}"
                ;;
        esac
    done
    if [[ -n "$cl" && "$cl" -gt 0 ]] 2>/dev/null; then
        dd bs=1 count="$cl" <&3 2>/dev/null
    fi
}

# Run the RCON handshake on a single keep-alive connection and send do_shutdown.
send_shutdown_rcon() {
    local password challenge md5 auth rc=1
    password="$(read_rcon_password)"
    exec 3<>"/dev/tcp/127.0.0.1/$RCON_PORT" || return 1

    challenge="$(rpc_request '<methodCall><methodName>challenge</methodName><params></params></methodCall>')"
    challenge="${challenge#*<string>}"
    challenge="${challenge%%</string>*}"
    if [[ -z "$challenge" ]]; then
        debug "unexpected challenge response"
    else
        md5="$(printf '%s' "$challenge:$password" | md5sum | cut -d' ' -f1)"
        auth="$(rpc_request "<methodCall><methodName>authenticate</methodName><params><param><value><string>$md5</string></value></param></params></methodCall>")"
        if [[ "$auth" == *"<string>authorized</string>"* ]]; then
            rpc_request "<methodCall><methodName>do_shutdown</methodName><params><param><value><string>$SHUTDOWN_SECONDS</string></value></param></params></methodCall>" >/dev/null
            rc=0
        else
            debug "RCON authentication failed: $auth"
        fi
    fi

    exec 3>&-
    exec 3<&-
    return $rc
}

SV_PORT="$(find_sv_port "$@")"
RCON_PORT=$((SV_PORT + 4))

cd "$SERVER_DIR" || exit 1

if [[ ! -f "./Bin64_dedicated/MiscreatedServer.exe" ]]; then
    echo "ERROR: MiscreatedServer.exe not found in $SERVER_DIR/Bin64_dedicated" >&2
    exit 1
fi

# Enable job control for the server launch so background jobs are not started with
# SIGINT ignored. The server's stdin is /dev/null because AMP's stdin belongs to this
# wrapper's stop watcher.
set -m
xvfb-run -a wine "./Bin64_dedicated/MiscreatedServer.exe" "$@" </dev/null &
SERVER_PID=$!
set +m

shopt -s nocasematch

# Watch stdin (AMP's console pipe) while the server runs. "stop" is turned into the
# RCON do_shutdown command, which makes the server announce the shutdown, kick players
# and exit cleanly.
STDIN_OPEN=1
while kill -0 "$SERVER_PID" 2>/dev/null; do
    if [[ $STDIN_OPEN -eq 1 ]]; then
        if IFS= read -r -t 0.5 line; then
            if [[ "$line" =~ ^[[:space:]]*stop[[:space:]]*$ ]]; then
                debug "Received stop; sending RCON do_shutdown $SHUTDOWN_SECONDS to 127.0.0.1:$RCON_PORT"
                deadline=$(( $(date +%s) + SHUTDOWN_RETRY_WINDOW ))
                until send_shutdown_rcon; do
                    if [[ $(date +%s) -ge $deadline ]] || ! kill -0 "$SERVER_PID" 2>/dev/null; then
                        debug "could not send RCON shutdown command; leaving server for AMP to stop"
                        break
                    fi
                    debug "RCON shutdown attempt failed; retrying in ${SHUTDOWN_RETRY_DELAY}s"
                    sleep "$SHUTDOWN_RETRY_DELAY"
                done
                # Wait for the server to exit (shutdown accepted or retries exhausted).
                break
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
