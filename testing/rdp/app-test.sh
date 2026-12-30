#!/bin/bash
# Testy RDP v aplikaci proti místnímu serveru FreeRDP v Dockeru.
#   app-test.sh          spustí server a testy balíčku RdpBackend
#   app-test.sh serve    nechá server běžet na portu 13389 a vypíše heslo
set -uo pipefail
cd "$(dirname "$0")"
PORT=13389; NAME=ra-rdp-app
RDP_TEST_PASSWORD="$(openssl rand -hex 8)"; export RDP_TEST_PASSWORD RDP_TEST_PORT=$PORT
docker build -q -t remoteapps-rdp-test . >/dev/null || exit 1
docker rm -f $NAME >/dev/null 2>&1
docker run -d --name $NAME -p "127.0.0.1:$PORT:3389" -e PW="$RDP_TEST_PASSWORD" remoteapps-rdp-test sh -c '
    Xvfb :1 -screen 0 1600x1000x24 >/dev/null 2>&1 & sleep 1; export DISPLAY=:1
    xclock -update 1 -bg "#c02020" -geometry 300x300+650+350 & xlogo -bg "#20a040" -geometry 200x200+100+100 & xlogo -bg "#2040c0" -geometry 200x200+1200+100 &
    winpr-hash3 -u tester -p "$PW" -f sam >/tmp/sam
    exec freerdp-shadow-cli3 /port:3389 /sam-file:/tmp/sam /sec:nla /log-level:INFO' >/dev/null
for _ in $(seq 20); do docker exec $NAME pgrep freerdp >/dev/null 2>&1 && nc -z 127.0.0.1 $PORT && break; sleep 0.5; done
sleep 1
if [[ "${1:-}" == serve ]]; then
    echo "Server běží na 127.0.0.1:$PORT, uživatel tester, heslo $RDP_TEST_PASSWORD. Ukončíš ho: docker rm -f $NAME"
    exit 0
fi
trap 'docker rm -f $NAME >/dev/null 2>&1' EXIT
cd ../../apple/Packages/RdpBackend && swift test "$@"
