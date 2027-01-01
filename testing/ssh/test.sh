#!/bin/bash
# Testy terminálu a souborů proti OpenSSH v Dockeru (je v něm i tmux) a proti serveru rude.py, který se chová hůř.
#   test.sh          spustí server a testy balíčku RemoteKit
#   test.sh windows  spustí server a testy terminálu pro Windows; další parametry dostane `dotnet test`
#   test.sh serve    nechá server běžet na portu 12222 a vypíše heslo
set -uo pipefail
cd "$(dirname "$0")"
PORT=12222; RUDE=12223; NAME=ra-ssh; EXTRA=()
if [[ "${1:-}" == windows ]]; then
    # Vlastní porty, aby testy mohly běžet zároveň s těmi pro Apple.
    PORT=12232; RUDE=12233; NAME=ra-ssh-windows; EXTRA=(-p 127.0.0.1:12234:2224 -p 127.0.0.1:12235:2225)
    export SSH_TEST_CONTAINER=$NAME SSH_TEST_SPECIAL_PORT=12234 SSH_TEST_ODD_PORT=12235
fi
SSH_TEST_PASSWORD="$(openssl rand -hex 8)"; export SSH_TEST_PASSWORD SSH_TEST_PORT=$PORT SSH_TEST_RUDE_PORT=$RUDE
docker build -q -t remoteapps-ssh-test . >/dev/null || exit 1
docker rm -f $NAME >/dev/null 2>&1
docker run -d --init --name $NAME -p "127.0.0.1:$PORT:22" -p "127.0.0.1:$RUDE:2222" ${EXTRA[@]+"${EXTRA[@]}"} -e PW="$SSH_TEST_PASSWORD" remoteapps-ssh-test >/dev/null
for _ in $(seq 40); do docker logs $NAME 2>&1 | grep -q "Server listening" && break; sleep 0.25; done
if [[ "${1:-}" == serve ]]; then
    echo "Server běží na 127.0.0.1:$PORT, uživatel tester, heslo $SSH_TEST_PASSWORD. Ukončíš ho: docker rm -f $NAME"
    exit 0
fi
trap 'docker rm -f $NAME >/dev/null 2>&1' EXIT
if [[ "${1:-}" == windows ]]; then
    shift
    TESTS="$(cd ../../windows/tests/RemoteApps.Ssh.Tests && pwd)"
    # OpenSSH po několika neúspěšných přihlášeních adresu na chvíli odmítá a testy jich schválně dělají hodně.
    docker exec $NAME sh -c 'echo "PerSourcePenalties no" > /etc/ssh/sshd_config.d/testy.conf && pkill -HUP -o -x sshd' || exit 1
    for _ in $(seq 40); do [[ $(docker logs $NAME 2>&1 | grep -c "Server listening on 0.0.0.0") -ge 2 ]] && break; sleep 0.25; done
    docker cp -q "$TESTS/odd.py" $NAME:/odd.py && docker exec -d $NAME python3 /odd.py || exit 1
    export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
    dotnet test "$TESTS/RemoteApps.Ssh.Tests.csproj" "$@"
    exit
fi
cd ../../apple/Packages/RemoteKit && swift test "$@"
