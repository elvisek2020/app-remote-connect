#!/bin/bash
# Vyzkouší rdp-spike proti místnímu serveru FreeRDP v Dockeru. Snímky ukládá do $OUT.
set -uo pipefail
cd "$(dirname "$0")"
BIN="${BIN:-../../rdp/spike/target/debug/rdp-spike}"
OUT="${OUT:-$(mktemp -d)}"; mkdir -p "$OUT"; PINS="$OUT/pins.txt"; : >"$PINS"
IMAGE=remoteapps-rdp-test
RDP_SPIKE_PASSWORD="$(openssl rand -hex 8)"; export RDP_SPIKE_PASSWORD
failed=0

docker build -q -t $IMAGE . >/dev/null || exit 1
trap 'docker rm -f ra-rdp ra-rdp-tls >/dev/null 2>&1' EXIT

start() { # jméno port zabezpečení; každý start má nový certifikát
    docker rm -f "$1" >/dev/null 2>&1
    docker run -d --name "$1" -p "127.0.0.1:$2:3389" -e PW="$RDP_SPIKE_PASSWORD" -e SEC="$3" $IMAGE sh -c '
        Xvfb :1 -screen 0 1600x1000x24 >/dev/null 2>&1 & sleep 1; export DISPLAY=:1
        xsetroot -solid "#1d4f7c" || echo "xsetroot selhal"
        xclock -bg "#c02020" -geometry 300x300+650+350 & xlogo -bg "#20a040" -geometry 200x200+100+100 & xlogo -bg "#2040c0" -geometry 200x200+1200+100 &
        winpr-hash3 -u tester -p "$PW" -f sam >/tmp/sam
        exec freerdp-shadow-cli3 /port:3389 /sam-file:/tmp/sam /sec:$SEC /log-level:INFO' >/dev/null
    for _ in $(seq 20); do nc -z 127.0.0.1 "$2" 2>/dev/null && docker exec "$1" pgrep freerdp >/dev/null && break; sleep 0.5; done
    sleep 1
}

check() { # název očekávaný-konec očekávaný-text odpověď volby...
    local name="$1" want="$2" text="$3" answer="$4"; shift 4
    local output status
    output="$(echo "$answer" | "$BIN" --host 127.0.0.1 --user tester --pins "$PINS" "$@" 2>&1)"; status=$?
    [[ $status -ne 0 ]] && status=1
    if [[ $status == "$want" && "$output" == *"$text"* ]]; then echo "OK     $name"; else echo "CHYBA  $name"; failed=1; fi
    sed 's/^/         /' <<<"$output" | cut -c1-260 | head -14
}

start ra-rdp 13389 nla & start ra-rdp-tls 13390 tls & wait
check "neschválený certifikát" 1 "heslo se neodeslalo" ne --port 13389 --out "$OUT/1.png"
check "schválený certifikát a přihlášení" 0 "Hotovo" ano --port 13389 --out "$OUT/2.png"
RDP_SPIKE_PASSWORD=spatne check "špatné heslo" 1 "nezdařilo" ne --port 13389 --out "$OUT/3.png"
check "známý certifikát, změna rozlišení" 0 "Hotovo" ne --port 13389 --out "$OUT/4.png" --resize 1280x800
check "server bez NLA" 1 "nezdařilo" ano --port 13390 --out "$OUT/5.png"
# Barvy v rozích oken musí sedět s tím, co server opravdu kreslí.
if python3 colors.py "$OUT/2.png" 660,360=c02020 299,200=20a040 1399,200=2040c0; then echo "OK     barvy"; else echo "CHYBA  barvy"; failed=1; fi
start ra-rdp 13389 nla
check "změněný certifikát" 1 "certifikát se změnil" ano --port 13389 --out "$OUT/6.png"
echo "Snímky: $OUT"
exit $failed
