#!/bin/bash
# Ovládání aplikace pro iPhone a iPad proti zkušebnímu Macu, každé zařízení ve vlastním dočasném simulátoru.
#   ui-test.sh [složka]   do složky uloží snímky obrazovky
# Druh zařízení mění DEVICES (výchozí "iPhone 18 Pro,iPad mini (A20 Pro)").
set -uo pipefail
cd "$(dirname "$0")"
SHOTS="${1:-}"; [[ -z "$SHOTS" ]] || { mkdir -p "$SHOTS"; SHOTS="$(cd "$SHOTS" && pwd)"; }
WORK="$(mktemp -d)"; DATA="${TMPDIR:-/tmp}/remoteapps-ui-tests"
IFS=, read -ra devices <<<"${DEVICES:-iPhone 18 Pro,iPad mini (A20 Pro)}"
simulators=()
cleanup() {
    for id in ${simulators[@]+"${simulators[@]}"}; do xcrun simctl shutdown "$id"; xcrun simctl delete "$id"; done >/dev/null 2>&1
    rm -rf "$WORK"
}
trap cleanup EXIT

for device in "${devices[@]}"; do
    id="$(xcrun simctl create "RemoteApps test" "$device")" || exit 1
    simulators+=("$id"); xcrun simctl boot "$id"
done
(cd ../../apple && { [[ -d RemoteApps.xcodeproj ]] || xcodegen generate; } && xcodebuild build-for-testing -project RemoteApps.xcodeproj -scheme iOSUITests \
    -destination "generic/platform=iOS Simulator" ARCHS=arm64 -derivedDataPath "$DATA" CODE_SIGN_IDENTITY=-) >"$WORK/build.log" 2>&1 ||
    { grep -E "error: " "$WORK/build.log" | sort -u >&2; exit 1; }

test_case() { # simulátor, test, výsledek
    (cd ../../apple && xcodebuild test-without-building -project RemoteApps.xcodeproj -scheme iOSUITests -only-testing:"RemoteAppsUITests/SessionUITests/$2" \
        -destination "platform=iOS Simulator,id=$1" -derivedDataPath "$DATA" -resultBundlePath "$WORK/$3.xcresult")
}

run() { # pořadí
    local id="${simulators[$1]}" log="$WORK/$1.log" started line profiles code=0
    started="$(REMOTEAPPS_STANDIN_PORT=0 REMOTEAPPS_STANDIN_OWNER=$$ ./serve.sh 2>/dev/null)" || return 1
    while IFS= read -r line; do export "${line?}" "TEST_RUNNER_$line"; done <<<"$started"
    xcrun simctl bootstatus "$id" >/dev/null 2>&1
    : >"$log"
    # První test chce prázdnou knihovnu a aplikaci nainstaluje, teprve pak je kam uložit připojení.
    test_case "$id" testAddingAMac "$1-1" >>"$log" 2>&1 || code=1
    profiles="$(xcrun simctl get_app_container "$id" cz.elvisek.remoteapps data)/Library/Application Support/RemoteApps/Profiles"
    mkdir -p "$profiles"
    cat >"$profiles/7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A01.json" <<JSON
{"schema": 1, "id": "7B0C6C0E-6E0B-4B55-9E0D-6B0C2E0C9A01", "kind": "macScreenSharing", "name": "Zkušební Mac", "host": "127.0.0.1",
 "port": $REMOTEAPPS_STANDIN_PORT, "username": "tester", "pictureMode": "standard", "sharesClipboard": true}
JSON
    test_case "$id" testMacSession "$1-2" >>"$log" 2>&1 || code=1
    grep -E "Test Case.*(passed|failed|skipped)|error: " "$log" | sort -u
    # Test vidí jen aplikaci. Tady se pozná, jestli Mac dostal přihlášení, psaní, zkratku a pohyb myší.
    python3 -I - "$REMOTEAPPS_STANDIN_RECORD" <<'PYTHON' || code=1
import json, sys
events = [json.loads(line) for line in open(sys.argv[1])]
of = lambda name: [event for event in events if event["event"] == name]
keys = [(event["keysym"], event["down"]) for event in of("key")]
checks = {
    "přihlášení typem 36": any(login["type"] == 36 and login.get("accepted") for login in of("login")) and all(login["type"] == 36 for login in of("login")),
    "klepnutí": any(event["mask"] & 1 for event in of("pointer")),
    "napsané aho": all((ord(letter), True) in keys for letter in "aho"),
    "Tab": (0xFF09, True) in keys,
    "nic nezůstalo stisknuté": all(keys.count((key, True)) <= keys.count((key, False)) for key, _ in keys),
}
# ⌘ musí být dole, když přijde Tab.
held = set()
together = False
for key, is_down in keys:
    if key == 0xFF09 and is_down: together = bool(held)
    (held.add if is_down else held.discard)(key)
checks["Tab s držením ⌘"] = together
for name, passed in checks.items(): print(("  ok    " if passed else "  CHYBA ") + name)
if not all(checks.values()): print("  klávesy:", [(hex(key), is_down) for key, is_down in keys][:60])
sys.exit(not all(checks.values()))
PYTHON
    ./serve.sh stop "$REMOTEAPPS_STANDIN_PORT"
    if [[ -n "$SHOTS" ]]; then
        for line in 1 2; do
            mkdir -p "$SHOTS/$1-$line"; xcrun xcresulttool export attachments --path "$WORK/$1-$line.xcresult" --output-path "$SHOTS/$1-$line" >/dev/null 2>&1
        done
        [[ $code == 0 ]] || cp "$log" "$SHOTS/$1-log.txt"
    fi
    return $code
}

tasks=(); failed=0
for index in "${!devices[@]}"; do run "$index" >"$WORK/$index.txt" 2>&1 & tasks+=($!); done
for index in "${!devices[@]}"; do
    wait "${tasks[$index]}" || failed=1
    echo "${devices[$index]}:"; cat "$WORK/$index.txt"
done
exit $failed
