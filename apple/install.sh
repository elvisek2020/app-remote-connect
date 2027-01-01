#!/bin/bash
# Sestaví podepsanou aplikaci, nahraje ji do připojeného iPadu nebo iPhonu a spustí ji.
#   install.sh mac                     totéž pro tenhle Mac, aplikace přijde do složky Aplikace
#   install.sh [část názvu zařízení]   název je potřeba, jen když je zařízení víc
set -euo pipefail
cd "$(dirname "$0")"
DATA="${TMPDIR:-/tmp}/remoteapps-device"; WORK="$(mktemp -d)"
APP="$DATA/Build/Products/Release-iphoneos/RemoteApps.app"
# Verze je čas sestavení, takže novější sestavení má vždycky vyšší.
VERSION="$(date +%Y%m%d.%H%M)"; NUMBERS=(MARKETING_VERSION="$VERSION" CURRENT_PROJECT_VERSION="$VERSION")
trap 'rm -rf "$WORK"' EXIT

if [[ "${1:-}" == mac ]]; then
    TARGET=/Applications/RemoteApps.app
    # Aplikace pod rukama by se vyměnila i s otevřenými relacemi.
    if pgrep -f "$TARGET/Contents/MacOS/RemoteApps" >/dev/null; then echo "RemoteApps na tomhle Macu běží. Ukonči ji a spusť skript znovu." >&2; exit 1; fi
    DATA="${TMPDIR:-/tmp}/remoteapps-mac"; APP="$DATA/Build/Products/Release/RemoteApps.app"
    echo "==> Sestavuji pro tenhle Mac"
    xcodegen generate --quiet
    rm -rf "$APP"
    # Mac, který Apple účet ještě nezná, se do něj při sestavení přidá.
    xcodebuild build -project RemoteApps.xcodeproj -scheme RemoteApps -configuration Release -destination "platform=macOS,arch=arm64" \
        -derivedDataPath "$DATA" "${NUMBERS[@]}" -allowProvisioningUpdates -allowProvisioningDeviceRegistration >"$WORK/build.log" 2>&1 ||
        { grep -E "error: " "$WORK/build.log" | sort -u >&2 || tail -20 "$WORK/build.log" >&2; exit 1; }
    codesign --verify --deep --strict "$APP" || { echo "Podpis sestavené aplikace nesedí, nic se nenahrálo." >&2; exit 1; }
    python3 -I signature.py "$APP" || true
    ditto "$APP" "$TARGET.new" && rm -rf "$TARGET" && mv "$TARGET.new" "$TARGET"
    open "$TARGET"
    echo "RemoteApps $VERSION je ve složce Aplikace a běží."
    exit 0
fi

xcrun devicectl list devices --json-output "$WORK/devices.json" >/dev/null
device="$(python3 -I - "$WORK/devices.json" "${1:-}" <<'PYTHON'
import json, sys
path, wanted = sys.argv[1:]
found = []
for device in json.load(open(path))["result"]["devices"]:
    about = device["properties"]
    hardware = about["hardware"]
    if hardware.get("productFamily") in ("iPad", "iPhone") and hardware.get("reality") != "simulated":
        found.append((about["state"]["name"], hardware["udid"], about["connection"].get("pairingState")))
matching = [device for device in found if wanted.casefold() in device[0].casefold()]
if not matching:
    names = ", ".join(name for name, _, _ in found)
    sys.exit(f"Zařízení „{wanted}“ nevidím. Vidím: {names}" if names else
             "Žádný iPad ani iPhone nevidím. Připoj ho kabelem, odemkni ho a potvrď na něm důvěru tomuto počítači.")
if len(matching) > 1:
    sys.exit("Zařízení je víc, přidej část názvu: " + ", ".join(name for name, _, _ in matching))
name, udid, pairing = matching[0]
if pairing != "paired":
    sys.exit(f"{name} není s tímto Macem spárovaný. Odemkni ho a potvrď na něm důvěru tomuto počítači.")
print(udid, name)
PYTHON
)"
udid="${device%% *}"; name="${device#* }"

# Bez režimu pro vývojáře by Xcode minutu čekal a pak ohlásil jen vypršení času.
xcrun devicectl device info details --device "$udid" --timeout 20 --json-output "$WORK/details.json" >/dev/null 2>&1 || true
if [[ "$(plutil -extract result.deviceProperties.developerModeStatus raw "$WORK/details.json" 2>/dev/null)" == disabled ]]; then
    echo "$name má vypnutý režim pro vývojáře. Zapni ho v Nastavení → Soukromí a zabezpečení → Režim pro vývojáře." >&2
    exit 1
fi

echo "==> Sestavuji pro: $name"
xcodegen generate --quiet
# Když se od minula změnil jen profil nebo ikony, Xcode je vymění, ale aplikaci znovu nepodepíše. Bez ní začne balíček znovu.
rm -rf "$APP"
# Zařízení, které Apple účet ještě nezná, se do něj při sestavení přidá.
xcodebuild build -project RemoteApps.xcodeproj -scheme RemoteApps -configuration Release -destination "platform=iOS,id=$udid" \
    -derivedDataPath "$DATA" "${NUMBERS[@]}" -allowProvisioningUpdates -allowProvisioningDeviceRegistration >"$WORK/build.log" 2>&1 ||
    { grep -E "error: " "$WORK/build.log" | sort -u >&2 || tail -20 "$WORK/build.log" >&2; exit 1; }

codesign --verify --deep --strict "$APP" || { echo "Podpis sestavené aplikace nesedí, nic se nenahrálo." >&2; exit 1; }
# Bez týmu v apple/Local.xcconfig profil není a platnost nejde zjistit. Nahrání to nebrání.
python3 -I signature.py "$APP" || true

echo "==> Nahrávám"
xcrun devicectl device install app --device "$udid" "$APP" >"$WORK/install.log" 2>&1 ||
    { cat "$WORK/install.log" >&2; exit 1; }
xcrun devicectl device process launch --device "$udid" --terminate-existing cz.elvisek.remoteapps >"$WORK/launch.log" 2>&1 ||
    { echo "Aplikace je nahraná, ale nespustila se. Odemkni zařízení a otevři ji ručně:" >&2; cat "$WORK/launch.log" >&2; exit 1; }
echo "RemoteApps $VERSION běží na: $name"
