#!/bin/bash
# Náhradní Mac pro testy klienta: skript ScriptedMac z balíčku AppleScreenSharing přes TCP na 127.0.0.1.
#   serve.sh               spustí server na pozadí a vypíše port, uživatele, heslo a soubory (KLÍČ=hodnota)
#   serve.sh stop [port]   ukončí server na portu, bez portu všechny
#   serve.sh check         spustí server a vyzkouší na něm všechny scénáře klientem ve Swiftu
# Nastavuje se proměnnými REMOTEAPPS_STANDIN_*:
#   PORT (15900, je-li volný; 0 = vyber sám), PASSWORD (jinak náhodné), RECORD (soubor se záznamem),
#   SECONDS (600; pak server skončí sám), OWNER (PID, s jehož koncem skončí i server),
#   SCENARIO (normal | wrong-proof | no-srp | stripped | wrong-version | refused | close | reset | silent),
#   AFTER_MS (1500; za jak dlouho po začátku relace přijde close, reset, silent), REASON (text odmítnutí),
#   WIDTH, HEIGHT (1280 × 800, jeden displej), SCREENS (1 | 2), SCALE (2 | 1), PICTURE (pattern | captured),
#   REPAINT_MS (0; po kolika ms se pohne obdélník), KEYBOARD (us | cs), PASTEBOARD (text ve schránce Macu)
# Za běhu server čte příkazy ze souboru COMMANDS, jeden na řádek:
#   repaint X Y Š V [vzorek], move MS (0 = stát), picture pattern|captured, size Š V, screens N, lock, unlock, keyboard us|cs [secure], pasteboard TEXT, secret TEXT,
#   cursor 1|2, pointer X Y, status N, bell, close, reset, silent, scenario JMÉNO (pro další spojení), stop
set -euo pipefail
cd "$(dirname "$0")"
PACKAGE="$(cd ../../vendor/marionette/Packages/AppleScreenSharing && pwd)"
BUNDLE="$PACKAGE/.build/debug/AppleScreenSharingTests.xctest/Contents/MacOS/AppleScreenSharingTests"
STAMP="$PACKAGE/.build/standin.stamp"
BASE="${TMPDIR:-/tmp}"; BASE="${BASE%/}/remoteapps-standin"

build() {
    [[ -f "$BUNDLE" && -f "$STAMP" && -z "$(find "$PACKAGE/.." -path '*/.build' -prune -o -name '*.swift' -newer "$STAMP" -print | head -1)" ]] && return
    echo "Sestavuji náhradní Mac…" >&2
    local log started; log="$(mktemp)"; started="$(mktemp)"
    swift build --package-path "$PACKAGE" --build-tests >"$log" 2>&1 || { grep -E 'error' "$log" >&2 || tail -20 "$log" >&2; rm -f "$log" "$started"; exit 1; }
    mv "$started" "$STAMP"; rm -f "$log"
}

# Testy pouští rovnou, ne přes `swift test`: ten drží zámek balíčku, takže by nešly dva servery najednou
# ani běžné testy vedle nich, a po zabití by nechal běžet svého potomka.
suite() {
    local xcode; xcode="$(xcode-select -p)"
    local platform="$xcode/Platforms/MacOSX.platform/Developer"
    export DYLD_FRAMEWORK_PATH="$platform/Library/Frameworks" DYLD_LIBRARY_PATH="$platform/usr/lib"
    exec "$xcode/Toolchains/XcodeDefault.xctoolchain/usr/libexec/swift/pm/swiftpm-testing-helper" \
        --test-bundle-path "$BUNDLE" --filter "$1" "$BUNDLE" --testing-library swift-testing
}

alive() { # složka; PID mohl mezitím dostat jiný program
    [[ -s "$1/pid" ]] && ps -p "$(cat "$1/pid")" -o command= 2>/dev/null | grep -q swiftpm-testing-helper
}

stop() { # složka
    touch "$1/stop"
    for _ in $(seq 60); do alive "$1" || break; sleep 0.05; done
    if alive "$1"; then kill -9 "$(cat "$1/pid")" 2>/dev/null || true; fi
    rm -rf "$1"
}

serve() {
    local dir; port=
    build
    mkdir -p "$BASE"; chmod 700 "$BASE"
    for dir in "$BASE"/*/; do [[ -s "$dir/port" ]] && ! alive "$dir" && rm -rf "$dir"; done
    if [[ -z "${REMOTEAPPS_STANDIN_PORT:-}" ]]; then
        REMOTEAPPS_STANDIN_PORT=15900
        ! nc -z 127.0.0.1 15900 2>/dev/null || REMOTEAPPS_STANDIN_PORT=0
    fi
    DIR="$(mktemp -d "$BASE/XXXXXX")"
    export REMOTEAPPS_STANDIN_PORT REMOTEAPPS_STANDIN_PASSWORD="${REMOTEAPPS_STANDIN_PASSWORD:-$(openssl rand -hex 12)}"
    export REMOTEAPPS_STANDIN_RECORD="${REMOTEAPPS_STANDIN_RECORD:-$DIR/record.jsonl}"
    export REMOTEAPPS_STANDIN_COMMANDS="$DIR/commands" REMOTEAPPS_STANDIN_STOP="$DIR/stop"
    : >"$REMOTEAPPS_STANDIN_COMMANDS"
    rm -f "$REMOTEAPPS_STANDIN_RECORD"
    (suite StandInServer) </dev/null >"$DIR/log" 2>&1 &
    echo $! >"$DIR/pid"
    for _ in $(seq 200); do
        port="$(sed -n 's/.*"event":"listening".*"port":\([0-9]*\).*/\1/p' "$REMOTEAPPS_STANDIN_RECORD" 2>/dev/null || true)"
        [[ -z "$port" ]] || break
        kill -0 "$(cat "$DIR/pid")" 2>/dev/null || break
        sleep 0.05
    done
    if [[ -z "$port" ]]; then
        echo "Server se nespustil:" >&2; sed '/skipped/d' "$DIR/log" >&2
        stop "$DIR"; exit 1
    fi
    export REMOTEAPPS_STANDIN_PORT="$port"
    echo "$port" >"$DIR/port"
}

case "${1:-}" in
"")
    serve
    echo "REMOTEAPPS_STANDIN_PORT=$port"
    echo "REMOTEAPPS_STANDIN_USER=tester"
    for name in PASSWORD RECORD COMMANDS; do key="REMOTEAPPS_STANDIN_$name"; echo "$key=${!key}"; done
    echo "REMOTEAPPS_STANDIN_PID=$(cat "$DIR/pid")"
    echo "Server běží na 127.0.0.1:$port. Ukončíš ho: $PWD/serve.sh stop $port" >&2 ;;
stop)
    for dir in "$BASE"/*/; do
        [[ -d "$dir" ]] || continue
        [[ -n "${2:-}" && "$(cat "$dir/port" 2>/dev/null)" != "$2" ]] || stop "${dir%/}"
    done ;;
check)
    export REMOTEAPPS_STANDIN_OWNER=$$ REMOTEAPPS_STANDIN_SECONDS=120
    serve
    trap 'stop "$DIR"' EXIT
    REMOTEAPPS_STANDIN_CHECK=1; export REMOTEAPPS_STANDIN_CHECK
    (suite StandInCheck) | sed '/skipped/d' ;;
*)
    sed -n '2,5p' "$0" >&2; exit 2 ;;
esac
