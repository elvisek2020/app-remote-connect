#!/bin/bash
# Vyzkouší knihovnu rdp/core bez aplikace: režimy obrazu proti FreeRDP v Dockeru i proti vlastnímu serveru (server/)
# a sdílenou složku a přesměrování proti vlastnímu serveru. Předtím pustí testy v Rustu. Potřebuje Docker a Rust.
set -uo pipefail
cd "$(dirname "$0")"
IMAGE=remoteapps-rdp-test; PORT=13409; PORT_420=13410; PORT_OWN=13411
WORK="$(mktemp -d)"; LOG="$WORK/server.log"; LOG_OTHER="$WORK/jiny.log"; SERVER=; OTHER=
RDP_TEST_PASSWORD="$(openssl rand -hex 8)"; export RDP_TEST_PASSWORD
export CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-$PWD/../../rdp/target}" PATH="$HOME/.cargo/bin:$PATH"
failed=0
trap 'for server in $SERVER $OTHER; do kill $server; wait $server 2>/dev/null; done; docker rm -f ra-rdp-core ra-rdp-core-420 >/dev/null 2>&1; rm -rf "$WORK"' EXIT

cargo test -q --locked --manifest-path ../../rdp/Cargo.toml -p remote-rdp -p ironrdp-rdpdr-native || failed=1
# Testy sdílené složky pro Windows tady spustit nejdou, aspoň se ale musí sestavit. Obraz i svazky sdílí s build-windows.sh.
docker build -q -t remoteapps-rust-windows ../../rdp/windows >/dev/null || exit 1
docker run --rm -v "$PWD/../../rdp:/src:ro" -v ra-rust-target:/target -v ra-rust-cargo:/usr/local/cargo/registry -w /src -e CARGO_TARGET_DIR=/target \
    remoteapps-rust-windows cargo test -q --no-run --locked -p ironrdp-rdpdr-native --target x86_64-pc-windows-gnu || failed=1
cargo build -q --locked --manifest-path ../../rdp/Cargo.toml -p remote-rdp --example probe || exit 1
cargo build -q --locked --manifest-path server/Cargo.toml || exit 1
PROBE="$CARGO_TARGET_DIR/debug/examples/probe"
docker build -q -t $IMAGE . >/dev/null || exit 1

start() { # jméno port volby serveru FreeRDP
    docker rm -f "$1" >/dev/null 2>&1
    docker run -d --name "$1" -p "127.0.0.1:$2:3389" -e PW="$RDP_TEST_PASSWORD" -e OPTIONS="${3:-}" $IMAGE sh -c '
        Xvfb :1 -screen 0 1600x1000x24 >/dev/null 2>&1 & export DISPLAY=:1
        for _ in $(seq 100); do [ -S /tmp/.X11-unix/X1 ] && break; sleep 0.1; done
        xclock -update 1 -bg "#c02020" -geometry 300x300+650+350 & xlogo -bg "#20a040" -geometry 200x200+100+100 & xlogo -bg "#2040c0" -geometry 200x200+1200+100 &
        winpr-hash3 -u tester -p "$PW" -f sam >/tmp/sam
        exec freerdp-shadow-cli3 /port:3389 /sam-file:/tmp/sam /sec:nla $OPTIONS /log-level:INFO' >/dev/null
    # Port na Macu otevře Docker hned, proto se ptá uvnitř: 0D3D je 3389.
    for _ in $(seq 60); do docker exec "$1" grep -qi ":0D3D 00000000:0000 0A" /proc/net/tcp /proc/net/tcp6 2>/dev/null && break; sleep 0.25; done
    sleep 1
}

report() { # název výsledek výstup
    if [[ $2 == 0 ]]; then echo "OK     $1"; else echo "CHYBA  $1"; failed=1; fi
    sed 's/^/         /' <<<"$3" | cut -c1-200
}

check() { # název text-který-má-být-ve-výpisu(regulární výraz) volby...
    local name="$1" want="$2" output status; shift 2
    output="$("$PROBE" "$@" 2>&1)"; status=$?
    [[ $status == 0 && $output =~ $want ]] || status=1
    report "$name" $status "$output"
}

start ra-rdp-core $PORT & start ra-rdp-core-420 $PORT_420 -gfx-avc444 & wait
COLORS=(660,360=c02020 299,200=20a040 1399,200=2040c0)
check "FreeRDP, běžný obraz" "kodovani 1" $PORT --graphics 0 "${COLORS[@]}"
check "FreeRDP, grafický kanál" "kodovani 2" $PORT --graphics 1 "${COLORS[@]}"
# Jestli FreeRDP v Debianu H.264 opravdu kóduje, záleží na jeho knihovnách; jistě to zkouší až vlastní server.
check "FreeRDP, H.264 s plnými barvami" "kodovani [23]" $PORT --graphics 2 "${COLORS[@]}"
check "FreeRDP, H.264 4:2:0" "kodovani [23]" $PORT_420 --graphics 2 "${COLORS[@]}"

openssl req -x509 -newkey rsa:2048 -nodes -keyout "$WORK/key.pem" -out "$WORK/cert.pem" -days 2 -subj /CN=zkouska 2>/dev/null
"$CARGO_TARGET_DIR/debug/rdp-test-server" $PORT_OWN "$WORK/cert.pem" "$WORK/key.pem" >"$LOG" & SERVER=$!
for _ in $(seq 50); do nc -z 127.0.0.1 $PORT_OWN 2>/dev/null && break; sleep 0.1; done
# Grafickým kanálem kreslí server jiné barvy, viz server/src/graphics.rs.
CHANNEL=(400,200=20a040 400,800=e08020 1200,500=8020a0)
check "běžný obraz" "kodovani 1" $PORT_OWN --graphics 0 400,200=c02020 1200,500=2040c0
check "grafický kanál bez H.264" "kodovani 2" $PORT_OWN --graphics 1 "${CHANNEL[@]}"
check "grafický kanál s H.264" "kodovani 3" $PORT_OWN --graphics 2 "${CHANNEL[@]}"
grep -q "graficky kanal h264-444" "$LOG"; report "server dostal nabídku H.264 s plnými barvami" $? "$(grep "graficky kanal" "$LOG")"
for graphics in 1 2; do
    check "změna velikosti, režim $graphics" "plocha 1280x800" $PORT_OWN --graphics $graphics --resize 1280x800 700,200=8020a0 300,100=20a040 300,700=e08020
done

mkdir -p "$WORK/ven/sdilena"; FOLDER="$WORK/ven/sdilena"
echo -n "dobrý den" >"$FOLDER/ahoj.txt"; echo -n "tajné" >"$WORK/ven/tajne.txt"
ln -s ../tajne.txt "$FOLDER/odkaz.txt"; ln -s .. "$FOLDER/ven"
check "sdílená složka" "slozka 1" $PORT_OWN --folder "$FOLDER" --seconds 4 400,200=c02020
DISK="$(grep "^disk\|^zarizeni" "$LOG")"
expected() { grep -qxF -- "$1" <<<"$DISK"; report "$1" $? ""; }
expected "disk jmeno ahoj.txt"
expected "disk cteni \\ahoj.txt dobrý den"
expected "disk zapis \\Od serveru žluťoučký.txt 16"
for path in '\..\tajne.txt' '\odkaz.txt' '\ven\tajne.txt' '\..\podstrceny.txt' '\ven\podstrceny.txt'; do expected "disk odmitnuto $path"; done
expected "disk hotovo"
[[ "$(grep -c "^zarizeni" <<<"$DISK")" == 1 ]]; report "nabízí se jen jeden disk" $? "$(grep "^zarizeni" <<<"$DISK")"
[[ "$(cat "$FOLDER/Od serveru žluťoučký.txt")" == "kůň od serveru" ]]; report "soubor od serveru je ve složce" $? "$(ls "$FOLDER")"
[[ ! -e "$WORK/ven/podstrceny.txt" ]]; report "ven ze složky se nic nedostalo" $? "$(ls "$WORK/ven")"

# Druhý server má stejný certifikát i heslo. Kdyby k němu knihovna došla, přihlásila by se a nabídla mu složku.
"$CARGO_TARGET_DIR/debug/rdp-test-server" $PORT_OWN "$WORK/cert.pem" "$WORK/key.pem" ::1 >"$LOG_OTHER" & OTHER=$!
for _ in $(seq 50); do nc -z ::1 $PORT_OWN 2>/dev/null && break; sleep 0.1; done
check "druhý server jde použít přímo" "kodovani 1" $PORT_OWN --host ::1 400,200=c02020
reached() { grep -c "^prihlaseni\|^zarizeni\|^schranka" "$LOG_OTHER"; }
REACHED="$(reached)"
grep -q "^prihlaseni ano" "$LOG_OTHER"; report "druhý server zapisuje přihlášení" $? "$(cat "$LOG_OTHER")"
elsewhere() { # název schránka cíl-v-hlášce
    local output
    output="$("$PROBE" $PORT_OWN --folder "$FOLDER" --clipboard "$2" --seconds 10 2>&1)"
    [[ $output == *"konec 9 "*"($3)"* ]]; report "$1" $? "$output"
    [[ "$(reached)" == "$REACHED" ]]; report "jiný server nic nedostal" $? "$(cat "$LOG_OTHER")"
}
elsewhere "přesměrování na jinou adresu" "presmeruj ::1 ::1" "[::1]:$PORT_OWN"
elsewhere "přesměrování na stejné jméno s jinou adresou" "presmeruj 127.0.0.1 ::1" "::1"
LOGINS="$(grep -c "^prihlaseni ano" "$LOG")"
check "přesměrování bez adresy pokračuje" "kodovani 1" $PORT_OWN --clipboard presmeruj --seconds 5 400,200=c02020
[[ "$(grep -c "^prihlaseni ano" "$LOG")" == $((LOGINS + 2)) ]]; report "klient se přihlásil znovu" $? "$(grep "^presmerovani\|^prihlaseni" "$LOG" | tail -3)"

check "složka, která neexistuje" "slozka 2" $PORT_OWN --folder "$WORK/neni" 400,200=c02020
exit $failed
