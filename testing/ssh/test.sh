#!/bin/bash
# Testy terminálu proti OpenSSH v Dockeru.
#   test.sh          spustí server a testy balíčku RemoteKit
#   test.sh serve    nechá server běžet na portu 12222 a vypíše heslo
set -uo pipefail
cd "$(dirname "$0")"
PORT=12222; RUDE=12223; NAME=ra-ssh
SSH_TEST_PASSWORD="$(openssl rand -hex 8)"; export SSH_TEST_PASSWORD SSH_TEST_PORT=$PORT SSH_TEST_RUDE_PORT=$RUDE
docker build -q -t remoteapps-ssh-test . >/dev/null || exit 1
docker rm -f $NAME >/dev/null 2>&1
docker run -d --init --name $NAME -p "127.0.0.1:$PORT:22" -p "127.0.0.1:$RUDE:2222" -e PW="$SSH_TEST_PASSWORD" remoteapps-ssh-test >/dev/null
for _ in $(seq 40); do docker logs $NAME 2>&1 | grep -q "Server listening" && break; sleep 0.25; done
if [[ "${1:-}" == serve ]]; then
    echo "Server běží na 127.0.0.1:$PORT, uživatel tester, heslo $SSH_TEST_PASSWORD. Ukončíš ho: docker rm -f $NAME"
    exit 0
fi
trap 'docker rm -f $NAME >/dev/null 2>&1' EXIT
cd ../../apple/Packages/RemoteKit && swift test "$@"
