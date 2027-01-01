#!/bin/bash
# Aktualizace aplikace pro Mac bez GitHubu: „vydání“ i vyměňovaná aplikace jsou v dočasné složce. Nainstalované aplikace,
# jejích dat ani předvoleb se nedotkne. Potřebuje tým v apple/Local.xcconfig, bez podpisu není co ověřovat.
#   update-test.sh [složka]   do složky uloží snímky oken O aplikaci a Nastavení
set -euo pipefail
cd "$(dirname "$0")"
SHOTS="${1:-}"; [[ -z "$SHOTS" ]] || { mkdir -p "$SHOTS"; SHOTS="$(cd "$SHOTS" && pwd)"; }
DATA="${UPDATE_TEST_BUILD:-${TMPDIR:-/tmp}/remoteapps-update-test}"
WORK="$(cd "$(mktemp -d)" && pwd -P)"
# S diakritikou, aby se ukázalo, že se s ní výměna srovná. Systém písmeno s čárkou v cestě rozkládá na dva znaky.
PLACE="$WORK/cíl"; TARGET="$PLACE/RemoteApps.app"; LOG="$WORK/log.txt"
LSREGISTER=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister
BUNDLE=cz.elvisek.remoteapps.updatetest
OLD=20261231.0100 NEW=20261231.0200 BROKEN=20261231.0300
server=
running() { ps -axww -o pid=,comm= | awk -v work="$WORK/" '{ pid = $1; sub(/^ *[0-9]+ +/, ""); if (index($0, work) == 1) print pid }'; }
cleanup() {
    for pid in $(running) $server; do kill "$pid" 2>/dev/null || true; done
    "$LSREGISTER" -u "$TARGET" "$DATA/Build/Products/Debug/RemoteApps.app" >/dev/null 2>&1 || true
    defaults delete "$BUNDLE" >/dev/null 2>&1 || true
    rm -f "$HOME/Library/Preferences/$BUNDLE.plist"
    chmod -R u+w "$WORK"; rm -rf "$WORK"
}
trap cleanup EXIT

echo "==> Sestavuji"
(cd ../../apple && xcodegen generate --quiet && xcodebuild build -project RemoteApps.xcodeproj -scheme RemoteApps -configuration Debug \
    -destination "platform=macOS,arch=arm64" -derivedDataPath "$DATA" MARKETING_VERSION=$OLD CURRENT_PROJECT_VERSION=$OLD) >"$WORK/build.log" 2>&1 ||
    { grep -E "error: " "$WORK/build.log" | sort -u >&2 || tail -20 "$WORK/build.log" >&2; exit 1; }

# Server, který spojení přijme a mlčí.
python3 -I -c '
import socket, sys
server = socket.create_server(("127.0.0.1", 0))
open(sys.argv[1], "w").write(str(server.getsockname()[1]))
clients = []
while True: clients.append(server.accept())' "$WORK/port" &
server=$!; disown
while [[ ! -s "$WORK/port" ]]; do sleep 0.1; done

# Proměnné z Info.plist dostane i aplikace, kterou spustí skript výměny. Vlastní bundle id odděluje předvolby a systém si
# zkušební aplikaci nesplete s nainstalovanou.
mkdir -p "$WORK/zaklad" "$WORK/data" "$WORK/packages" "$PLACE" "$WORK/vydani"
BASE="$WORK/zaklad/RemoteApps.app"; ditto "$DATA/Build/Products/Debug/RemoteApps.app" "$BASE"
plutil -insert LSEnvironment -json "{\"REMOTEAPPS_DATA\": \"$WORK/data\", \"REMOTEAPPS_UPDATE_TEST\": \"$WORK\", \"REMOTEAPPS_UPDATE_TEST_PORT\": \"$(cat "$WORK/port")\"}" "$BASE/Contents/Info.plist"
plutil -replace CFBundleIdentifier -string "$BUNDLE" "$BASE/Contents/Info.plist"
(cd "$WORK" && codesign -d --extract-certificates="$WORK/cert" "$BASE" 2>/dev/null); IDENTITY="$(shasum "$WORK/cert0" | cut -d' ' -f1)"
sign() { codesign -f -s "$IDENTITY" --timestamp=none --preserve-metadata=entitlements,flags,runtime "${@:2}" "$1" 2>/dev/null; }
copy() { rm -rf "$WORK/kopie"; mkdir "$WORK/kopie"; APP="$WORK/kopie/RemoteApps.app"; ditto "$BASE" "$APP"; version "${1:-$NEW}"; }
version() { plutil -replace CFBundleShortVersionString -string "$1" "$APP/Contents/Info.plist"; plutil -replace CFBundleVersion -string "$1" "$APP/Contents/Info.plist"; }
pack() { ditto -c -k --sequesterRsrc --keepParent "$APP" "$1"; }

copy; sign "$APP"; pack "$WORK/packages/v-poradku.zip"; cp "$WORK/packages/v-poradku.zip" "$WORK/vydani/$NEW.zip"
copy; sign "$APP"; echo podvrh >>"$APP/Contents/Resources/THIRD_PARTY_LICENSES.md"; pack "$WORK/packages/podvrzeny-soubor.zip"
copy; sign "$APP"; cp /usr/bin/true "$APP/Contents/MacOS/RemoteApps"; pack "$WORK/packages/podvrzeny-program.zip"
copy; codesign -f -s - --preserve-metadata=entitlements "$APP" 2>/dev/null; pack "$WORK/packages/cizi-podpis.zip"
copy; plutil -replace CFBundleIdentifier -string cz.elvisek.jina "$APP/Contents/Info.plist"; sign "$APP"; pack "$WORK/packages/jina-aplikace.zip"
copy 20261230.0100; sign "$APP"; pack "$WORK/packages/starsi.zip"
copy; rm "$APP/Contents/embedded.provisionprofile"; sign "$APP"; pack "$WORK/packages/bez-profilu.zip"
copy; codesign -f -s "$IDENTITY" --timestamp=none "$APP" 2>/dev/null; pack "$WORK/packages/bez-opravneni.zip"
copy; plutil -replace LSMinimumSystemVersion -string 99.0 "$APP/Contents/Info.plist"; sign "$APP"; pack "$WORK/packages/novejsi-macos.zip"
copy; mv "$APP" "$WORK/kopie/Jina.app"; ln -s /System/Applications/Chess.app "$APP"; pack "$WORK/packages/odkaz.zip"
rm -rf "$WORK/kopie"; mkdir -p "$WORK/kopie/RemoteApps.app"; APP="$WORK/kopie/RemoteApps.app"; pack "$WORK/packages/prazdny.zip"
# Podpis i povolení sedí, ale program hned skončí.
copy $BROKEN; echo 'int main(void) { return 1; }' >"$WORK/konec.c"; cc -o "$APP/Contents/MacOS/RemoteApps" "$WORK/konec.c"
codesign -d --entitlements "$WORK/opravneni.plist" --xml "$BASE" 2>/dev/null
codesign -f -s "$IDENTITY" --timestamp=none --options runtime --entitlements "$WORK/opravneni.plist" "$APP" 2>/dev/null; pack "$WORK/vydani/$BROKEN.zip"

leftovers() { find "${TMPDIR:-/tmp}" -maxdepth 1 -name 'RemoteAppsUpdate-*' 2>/dev/null | wc -l | tr -d ' '; }
before="$(leftovers)"
failed=0
check() { # popis, očekávané, skutečné
    if [[ "$3" == $2 ]]; then echo "  ok    $1"; else echo "  CHYBA $1: $3"; failed=1; fi
}
logged() { sed -n "s/^$1: //p" "$LOG" | tail -1; }
latest() { # verze [soubor]
    printf '{"tag_name": "v%s", "assets": [{"name": "RemoteApps-macOS.zip", "browser_download_url": "file://%s"}]}' "$1" "$WORK/vydani/${2:-$1}.zip" >"$WORK/latest.json"
}
install_old() { rm -rf "$TARGET"; APP="$TARGET"; ditto "$BASE" "$TARGET"; version $OLD; sign "$TARGET"; }
installed() { plutil -extract CFBundleShortVersionString raw "$TARGET/Contents/Info.plist"; }
launch() { # krok
    rm -f "$LOG"
    open -n -g "$TARGET" --args -RemoteAppsUpdateTest "$1" -ApplePersistenceIgnoreState YES
    for _ in $(seq 40); do [[ -s "$LOG" ]] && break; sleep 0.25; done
    [[ -s "$LOG" ]] || { echo "Zkušební aplikace se nespustila." >&2; exit 1; }
}
finish() { for _ in $(seq 240); do [[ -z "$(running)" ]] && return; sleep 0.25; done; echo "Zkušební aplikace se neukončila." >&2; exit 1; }
# Výměna skončila, když se aplikace ohlásila podruhé a skript po sobě uklidil.
settle() { for _ in $(seq 240); do [[ "$(grep -c '^start:' "$LOG")" -ge 2 && "$(ls -A "$PLACE")" == RemoteApps.app ]] && return; sleep 0.25; done; }
stop() { for pid in $(running); do kill "$pid"; done; finish; }

echo "==> Stažené balíčky"
install_old; latest $NEW; launch reject; finish
check "správná nová verze projde" "přijato" "$(logged v-poradku)"
check "změněný soubor" badSignature "$(logged podvrzeny-soubor)"
check "vyměněný program" badSignature "$(logged podvrzeny-program)"
check "cizí podpis" badSignature "$(logged cizi-podpis)"
check "jiný bundle id" otherApp "$(logged jina-aplikace)"
check "starší verze pod novým číslem" wrongVersion "$(logged starsi)"
check "chybějící profil" noProfile "$(logged bez-profilu)"
check "jiná oprávnění" otherEntitlements "$(logged bez-opravneni)"
check "novější macOS" 'needsSystem("99.0")' "$(logged novejsi-macos)"
check "odkaz místo aplikace" noBundle "$(logged odkaz)"
check "prázdný balíček" noBundle "$(logged prazdny)"
latest 20261230.0100; launch reject; finish
check "starší vydání" notNewer "$(logged starsi)"

echo "==> Kontrola"
latest $OLD; launch check; finish
check "stejná verze" "Máš nejnovější verzi | RemoteApps $OLD je aktuální. | OK" "$(logged okno)"
latest $NEW podvrh; cp "$WORK/packages/podvrzeny-soubor.zip" "$WORK/vydani/podvrh.zip"; launch check; finish
check "podvržené vydání se nenainstaluje" "Aktualizace se nepovedla | *není podepsaná stejně*" "$(logged okno)"
check "zůstala původní verze" $OLD "$(installed)"
latest $NEW; chmod 555 "$PLACE"; launch check; finish
check "složka bez práva zápisu" "Aktualizace se nepovedla | Do složky $WORK/c*l nemáš právo*" "$(logged okno)"
# Nabídla ji sama, ale po souhlasu se musí ozvat, i když selže hned první krok.
defaults delete "$BUNDLE" lastUpdateCheck; launch automatic; finish; chmod 755 "$PLACE"
check "totéž při automatické kontrole" "Aktualizace se nepovedla | Do složky $WORK/c*l nemáš právo*" "$(logged okno)"
launch sheet; finish
check "rozepsané okno" "Máš rozepsané okno*" "$(logged okno)"
check "nic nezůstalo ve složce" RemoteApps.app "$(ls -A "$PLACE")"

echo "==> Výměna"
launch session; settle
check "upozornění na běžící relaci" "Je dostupná nová verze*Máš otevřené připojení, aktualizace ho ukončí.*" "$(logged okno)"
check "nová verze je na místě" $NEW "$(installed)"
check "a běží" $NEW "$(logged start)"
codesign --verify --deep --strict "$TARGET" && signature=ok || signature=chyba
check "podpis po výměně" ok "$signature"
check "nic nezůstalo ve složce" RemoteApps.app "$(ls -A "$PLACE")"
stop

echo "==> Návrat"
install_old; latest $BROKEN; launch check; settle; sleep 1
check "vrátila se stará verze" $OLD "$(installed)"
check "a běží" $OLD "$(logged start)"
check "řekne proč" "Aktualizace se nepovedla | Verze $BROKEN se na tomhle Macu nespustila*" "$(logged okno)"
check "nic nezůstalo ve složce" RemoteApps.app "$(ls -A "$PLACE")"
stop
check "pamatuje si přeskočenou verzi" $BROKEN "$(defaults read "$BUNDLE" skippedUpdateVersion)"

echo "==> Automatická kontrola"
last() { defaults write "$BUNDLE" lastUpdateCheck -date "$(date -u -v "$1" +%Y-%m-%dT%H:%M:%SZ)"; }
defaults delete "$BUNDLE" lastUpdateCheck; launch automatic; finish
check "přeskočenou verzi nenabízí" "" "$(logged okno)"
check "ale hledala" "????-??-??*" "$(defaults read "$BUNDLE" lastUpdateCheck 2>&1)"
latest $NEW; last -23H; launch automatic; finish
check "týž den se neptá znovu" "" "$(logged okno)"
last -25H; defaults write "$BUNDLE" autoCheckUpdates -bool false; launch automatic; finish
check "vypnutá se neptá" "" "$(logged okno)"
defaults delete "$BUNDLE" autoCheckUpdates; launch automatic; settle
check "další verzi ano, i s možností přeskočit" "Je dostupná nová verze*Přeskočit tuto verzi" "$(logged okno)"
check "a nainstaluje ji" $NEW "$(installed)"
stop
check "stažené soubory jsou uklizené" "$before" "$(leftovers)"

if [[ -n "$SHOTS" ]]; then
    install_old; launch windows
    # Skutečné okno i se stínem jde vyfotit, jen když má Terminál povolené nahrávání obrazovky.
    while [[ -n "$(running)" ]]; do
        while read -r name id; do [[ -e "$SHOTS/$name-okno.png" ]] || screencapture -x -o -l "$id" "$SHOTS/$name-okno.png" 2>/dev/null || true; done < <(sed -n 's/^okno-id: //p' "$LOG")
        sleep 0.2
    done
    cp "$WORK"/*.png "$SHOTS/"
    echo "Nabídka: $(logged nabídka)"
fi
exit $failed
