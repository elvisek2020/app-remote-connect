#!/bin/bash
# Testy RDP v aplikaci proti místnímu serveru FreeRDP v Dockeru a vlastnímu serveru (server/). Potřebuje Docker a Rust.
#   app-test.sh          spustí servery a testy balíčku RdpBackend (potřebuje rdp/build.sh)
#   app-test.sh windows  totéž pro aplikaci pro Windows: testy RemoteApps.Rdp běží na Macu (potřebuje rdp/build-windows.sh)
#   app-test.sh serve    nechá server běžet na portu 13389 a vypíše heslo
# Další argumenty dostane swift test nebo dotnet test.
set -uo pipefail
cd "$(dirname "$0")"
MODE="${1:-}"
PORT=13389; PORT_OWN=13388; NAME=ra-rdp-app; OPTIONS=(); SERVER=; WORK=
RDP_TEST_PASSWORD="$(openssl rand -hex 8)"; export RDP_TEST_PASSWORD
if [[ $MODE == windows ]]; then
    # Vlastní porty, aby šly obojí testy pustit naráz. Druhý server v kontejneru nabízí jen TLS bez NLA.
    PORT=13399; PORT_OWN=13398; NAME=ra-rdp-win; OPTIONS=(-p "127.0.0.1:13397:3390" -e TLS_SERVER=1)
    export RDP_TEST_PORT_TLS=13397 RDP_TEST_CONTAINER=$NAME
fi
# Úklid platí i pro neúspěšnou přípravu; server na hraní se nechá běžet.
if [[ $MODE != serve ]]; then
    trap '[[ -z $SERVER ]] || { kill $SERVER; wait $SERVER 2>/dev/null; }; docker rm -f $NAME >/dev/null 2>&1; rm -rf "$WORK"' EXIT
    WORK="$(mktemp -d)"; export RDP_TEST_SERVER_LOG="$WORK/server.log" RDP_TEST_PORT_DESKTOP=$PORT_OWN
    # Vlastní server umí schránku, změnu velikosti, H.264 a sdílenou složku. Překlad sdílí s knihovnou, aby trval jen napoprvé.
    export CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/../../rdp/target}" PATH="$HOME/.cargo/bin:$PATH"
    cargo build -q --locked --manifest-path server/Cargo.toml || exit 1
    openssl req -x509 -newkey rsa:2048 -nodes -keyout "$WORK/key.pem" -out "$WORK/cert.pem" -days 2 -subj /CN=zkouska 2>/dev/null
    "$CARGO_TARGET_DIR/debug/rdp-test-server" $PORT_OWN "$WORK/cert.pem" "$WORK/key.pem" >"$RDP_TEST_SERVER_LOG" & SERVER=$!
fi
export RDP_TEST_PORT=$PORT
docker build -q -t remoteapps-rdp-test . >/dev/null || exit 1
docker rm -f $NAME >/dev/null 2>&1
docker run -d --name $NAME -p "127.0.0.1:$PORT:3389" ${OPTIONS[@]+"${OPTIONS[@]}"} -e PW="$RDP_TEST_PASSWORD" remoteapps-rdp-test sh -c '
    listens() { grep -qi ":$1 00000000:0000 0A" /proc/net/tcp /proc/net/tcp6; }
    Xvfb :1 -screen 0 1600x1000x24 >/dev/null 2>&1 & export DISPLAY=:1
    for _ in $(seq 100); do [ -S /tmp/.X11-unix/X1 ] && break; sleep 0.1; done
    xclock -update 1 -bg "#c02020" -geometry 300x300+650+350 & xlogo -bg "#20a040" -geometry 200x200+100+100 & xlogo -bg "#2040c0" -geometry 200x200+1200+100 &
    stdbuf -oL xev -geometry 300x200+100+600 >>/tmp/xev.log 2>&1 &
    winpr-hash3 -u tester -p "$PW" -f sam >/tmp/sam
    # Až poběží první server (port 3389 je 0D3D): certifikát vyrábí oba do stejného souboru a naráz by nesouhlasil s klíčem.
    [ -z "$TLS_SERVER" ] || { for _ in $(seq 100); do listens 0D3D && break; sleep 0.1; done; exec freerdp-shadow-cli3 /port:3390 /sam-file:/tmp/sam /sec:tls /log-level:INFO; } &
    exec freerdp-shadow-cli3 /port:3389 /sam-file:/tmp/sam /sec:nla /log-level:INFO' >/dev/null
# Port na Macu otevře Docker hned, proto se ptá uvnitř: 0D3D je 3389, 0D3E je 3390.
LAST=0D3D; [[ $MODE != windows ]] || LAST=0D3E
for _ in $(seq 60); do docker exec $NAME grep -qi ":$LAST 00000000:0000 0A" /proc/net/tcp /proc/net/tcp6 2>/dev/null && break; sleep 0.25; done
case "$MODE" in
serve)
    echo "Server běží na 127.0.0.1:$PORT, uživatel tester, heslo $RDP_TEST_PASSWORD. Ukončíš ho: docker rm -f $NAME" ;;
windows)
    shift
    export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
    dotnet test ../../windows/tests/RemoteApps.Rdp.Tests/RemoteApps.Rdp.Tests.csproj "$@" ;;
*)
    cd ../../apple/Packages/RdpBackend && swift test "$@" ;;
esac
