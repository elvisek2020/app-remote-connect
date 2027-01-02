#!/bin/bash
# Sestaví podepsanou aplikaci pro Mac a vydá ji na GitHubu jako v<čas sestavení>. Odtud ji berou aktualizace v aplikaci.
#   publish.sh              sestaví, ověří, ukáže, co se zveřejní, a po potvrzení vydá
#   publish.sh --windows    totéž, ale bez aplikace pro Windows se nevydá
#   publish.sh --dry-run    totéž bez zveřejnění; na GitHub ani do Apple účtu nic neposílá, aplikaci pro Windows nepodepíše a balíček nechá v dočasné složce
# Vydává se jen commit, který už je na GitHubu. Přidá se i windows/out/RemoteApps.exe (windows/build.sh), když je novější než poslední změna.
# K němu patří podpis z windows/sign.sh: bez něj aplikace pro Windows novou verzi nenabídne, jen před ní varuje.
set -euo pipefail
cd "$(dirname "$0")"
REPO=elvisek2020/app-remote-connect
DATA="${PUBLISH_BUILD:-${TMPDIR:-/tmp}/remoteapps-publish}"; APP="$DATA/Build/Products/Release/RemoteApps.app"; OUT="$DATA/vydani"
ZIP="$OUT/RemoteApps-macOS.zip"; EXE=../windows/out/RemoteApps.exe
VERSION="$(date +%Y%m%d.%H%M)"
dry= windows=
for argument in "$@"; do
    case "$argument" in
        --dry-run) dry=1 ;;
        --windows) windows=1 ;;
        *) echo "Neznámý parametr $argument. Umím --dry-run a --windows." >&2; exit 2 ;;
    esac
done
# Zkouška bez zveřejnění překážky jen vypíše.
problem() { echo "$1" >&2; [[ -n "$dry" ]] || exit 1; }

git diff --quiet HEAD && [[ -z "$(git ls-files --others --exclude-standard ..)" ]] || problem "Ve složce jsou neuložené změny, nejdřív je commitni."
[[ -n "$dry" ]] || git fetch -q origin main
COMMIT="$(git rev-parse HEAD)"
[[ "$COMMIT" == "$(git rev-parse origin/main)" ]] || problem "Poslední commit není na GitHubu (origin/main), nejdřív ho pošli."
[[ -n "$dry" ]] || gh auth status >/dev/null 2>&1 || problem "GitHub nezná tvoje přihlášení, spusť: gh auth login"
# Verze uvnitř programu: od verze vydání se liší, protože vznikl dřív. Aplikace pro Windows porovnává jen ji.
read_version() {
    python3 -I - "$1" <<'PYTHON'
import re, sys
program = "RemoteApps\0".encode("utf-16-le")
found = set(re.findall("ProductName\0".encode("utf-16-le") + rb"(?:\0\0)*" + re.escape(program) + rb".{0,16}?" + re.escape("ProductVersion\0".encode("utf-16-le"))
    + rb"(?:\0\0)*((?:\d\0){8}\.\0(?:\d\0){4})\0\0", open(sys.argv[1], "rb").read(), re.S))
if len(found) != 1: sys.exit(1)
print(found.pop().decode("utf-16-le"))
PYTHON
}
exe_version= missing=
if [[ ! -f "$EXE" ]]; then missing="Chybí windows/out/RemoteApps.exe, sestav ho skriptem windows/build.sh."
elif [[ "$(stat -f %m "$EXE")" -le "$(git log -1 --format=%ct -- ../windows ../rdp)" ]]; then missing="RemoteApps.exe je starší než poslední změna ve windows nebo rdp, sestav ho znovu."
elif ! exe_version="$(read_version "$EXE")"; then missing="Z RemoteApps.exe nejde přečíst verze, sestav ho skriptem windows/build.sh."
fi
if [[ -z "$missing" ]]; then windows=1
elif [[ -n "$windows" ]]; then problem "$missing"; windows=
else
    echo "POZOR: vydání bude bez aplikace pro Windows a kdo ji má, o něm neuvidí žádnou zprávu. $missing" >&2
    if [[ -z "$dry" ]]; then
        read -r -p "Vydat jen pro Mac? Napiš ano: " answer
        [[ "$answer" == ano ]] || { echo "Nic se nezveřejnilo."; exit 1; }
    fi
fi

mkdir -p "$OUT"; rm -rf "$APP" "$OUT"/*
echo "==> Sestavuji verzi $VERSION"
xcodegen generate --quiet
signing=(-allowProvisioningUpdates -allowProvisioningDeviceRegistration); [[ -z "$dry" ]] || signing=()
# Bez ladicích údajů: jsou v nich cesty z tohoto Macu.
xcodebuild build -project RemoteApps.xcodeproj -scheme RemoteApps -configuration Release -destination "platform=macOS,arch=arm64" -derivedDataPath "$DATA" \
    MARKETING_VERSION="$VERSION" CURRENT_PROJECT_VERSION="$VERSION" DEPLOYMENT_POSTPROCESSING=YES STRIP_STYLE=non-global \
    OTHER_CFLAGS="\$(inherited) -ffile-prefix-map=$HOME=/build" \
    ${signing[@]+"${signing[@]}"} >"$OUT/build.log" 2>&1 ||
    { grep -E "error: " "$OUT/build.log" | sort -u >&2 || tail -20 "$OUT/build.log" >&2; exit 1; }
# Generování projektu přepisuje Info.plist, z commitu se nesmí lišit.
git diff --quiet HEAD -- . || problem "Sestavení změnilo soubory v gitu, commitni je a spusť vydání znovu."

echo "==> Balím a ověřuji"
ditto -c -k --sequesterRsrc --keepParent "$APP" "$ZIP"
# Ověřuje se to, co se stáhne, ne to, co se sestavilo.
mkdir "$OUT/kontrola"; ditto -x -k "$ZIP" "$OUT/kontrola"; CHECKED="$OUT/kontrola/RemoteApps.app"
codesign --verify --deep --strict "$CHECKED" || { echo "Podpis aplikace nesedí." >&2; exit 1; }
codesign -d --entitlements "$OUT/opravneni.plist" --xml "$CHECKED" 2>/dev/null
[[ -f "$CHECKED/Contents/embedded.provisionprofile" ]] || { echo "V aplikaci chybí profil, chybí tým v apple/Local.xcconfig." >&2; exit 1; }
security cms -D -i "$CHECKED/Contents/embedded.provisionprofile" >"$OUT/profil.plist" 2>/dev/null
python3 -I signature.py "$CHECKED"
python3 -I - "$VERSION" "$CHECKED" "$OUT/opravneni.plist" "$OUT/profil.plist" ${windows:+"$EXE"} <<'PYTHON'
import os, plistlib, sys
version, app, entitlements, profile, *exe = sys.argv[1:]
load = lambda path: plistlib.load(open(path, "rb"))
info, rights, profile = load(app + "/Contents/Info.plist"), load(entitlements), load(profile)
if {info["CFBundleShortVersionString"], info["CFBundleVersion"]} != {version}: sys.exit("Verze v aplikaci nesouhlasí.")
if info["CFBundleIdentifier"] != "cz.elvisek.remoteapps": sys.exit("Aplikace má jiný bundle id.")
if rights.get("com.apple.security.get-task-allow"): sys.exit("Aplikace jde ladit, takže by jí jiný program mohl číst paměť s hesly. Nevydávám ji.")
if not rights.get("keychain-access-groups"): sys.exit("Aplikace nemá oprávnění ke Klíčence, aktualizace by ji odmítla.")
devices = len(profile.get("ProvisionedDevices", []))
print(f"Spustí se jen na registrovaných Macích, je jich {devices}.")
# Prozradila by jméno účtu na tomhle Macu. Odstraňuje ji sestavení výš, v knihovnách rdp/build.sh a vendor/marionette/Scripts/build-deps.sh.
home = os.path.expanduser("~")
def has_home(path):
    content = open(path, "rb").read()
    return any(home.encode(encoding) in content for encoding in ("utf-8", "utf-16-le"))
for path in [os.path.join(folder, name) for folder, _, names in os.walk(app) for name in names] + exe:
    if has_home(path): sys.exit(f"V souboru {os.path.basename(path)} zůstala cesta do domovské složky.")
print("Zveřejní se i tyhle osobní údaje:")
print("  - v podpisu: jméno certifikátu (jméno nebo e-mail vývojářského účtu), číslo týmu a jméno držitele")
print(f"  - v profilu: jméno týmu, {len(profile['DeveloperCertificates'])}x certifikát a identifikátory zařízení ({devices})")
PYTHON
rm -rf "$OUT/kontrola" "$OUT/opravneni.plist" "$OUT/profil.plist"

files=("$ZIP") uploads=("$ZIP")
if [[ -n "$windows" ]]; then
    PROGRAM="$OUT/RemoteApps-Windows.exe"; cp "$EXE" "$PROGRAM"; files+=("$PROGRAM")
    # Podpis platí pro verzi a obsah dohromady. Sestavení pro Mac chvíli trvá a program mezitím mohl někdo vyměnit.
    [[ "$(read_version "$PROGRAM")" == "$exe_version" ]] || { echo "RemoteApps.exe se během vydání změnil, spusť ho znovu." >&2; exit 1; }
    # Popisek za # čte aplikace pro Windows (Release.cs), název souboru zůstává.
    uploads+=("$PROGRAM#RemoteApps-Windows.exe $exe_version")
    if [[ -n "$dry" ]]; then echo "Zkouška nesahá na Klíčenku, takže RemoteApps-Windows.exe zůstal bez podpisu."
    else
        ../windows/sign.sh "$PROGRAM" "$exe_version" "$PROGRAM.sig"
        files+=("$PROGRAM.sig"); uploads+=("$PROGRAM.sig")
    fi
fi
previous=
[[ -n "$dry" ]] || previous="$(gh release list --repo "$REPO" --limit 1 --json tagName --jq '.[0].tagName // empty')"
{
    cat <<EOF
**Mac** (čip Apple, macOS 26 nebo novější): \`RemoteApps-macOS.zip\`. Rozbal ho a přetáhni RemoteApps do složky Aplikace. Spustí se jen na Macích, které jsou zaregistrované u autora; na jiném si ji [sestav](https://github.com/$REPO#sestavení).

Aplikace je podepsaná, ale není ověřená u Applu. Když ji macOS napoprvé odmítne otevřít, jdi do Nastavení systému → Soukromí a zabezpečení a klikni na **Přesto otevřít**.

Kdo už RemoteApps na Macu má, najde novou verzi v nabídce RemoteApps → **Zkontrolovat aktualizace…**
EOF
    [[ -z "$windows" ]] || cat <<'EOF'

**Windows** 10 a 11 (x64): stáhni `RemoteApps-Windows.exe`, spusť ho a klikni na **Nainstalovat**. Práva správce nepotřebuje. Windows před ním nejspíš varují jako před programem od neznámého vydavatele, protože nemá placený certifikát.

Kdo už RemoteApps ve Windows má, najde novou verzi v ⋯ → **Zkontrolovat aktualizace**. Starší verze, která ji neumí nainstalovat sama: zavři ji, spusť nový soubor a nech ho nainstalovat. Připojení i hesla zůstanou a příště už se aktualizuje sama. Starý soubor a jeho zástupce pak smaž, jinak by se přes ně dál otevírala stará verze. Soubor s koncovkou `.sig` nestahuj, aplikace podle něj novou verzi ověřuje.
EOF
    printf '\nVerzi pro iPhone a iPad si [sestav](https://github.com/%s#sestavení).\n' "$REPO"
    [[ -z "$previous" ]] || printf '\nZměny: https://github.com/%s/compare/%s...v%s\n' "$REPO" "$previous" "$VERSION"
} >"$OUT/popis.md"

echo "==> Vydání v$VERSION"
ls -lh "${files[@]}" | awk '{ print "  " $5 "  " $NF }'
if [[ -n "$dry" ]]; then echo "Zkouška skončila, nic se nezveřejnilo. Popis vydání: $OUT/popis.md"; exit 0; fi
read -r -p "Zveřejnit na github.com/$REPO? Napiš ano: " answer
[[ "$answer" == ano ]] || { echo "Nic se nezveřejnilo."; exit 1; }
gh release create "v$VERSION" "${uploads[@]}" --repo "$REPO" --target "$COMMIT" --title "RemoteApps $VERSION" --notes-file "$OUT/popis.md"
echo "Vydáno: https://github.com/$REPO/releases/tag/v$VERSION"
