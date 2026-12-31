#!/bin/bash
# Sestaví aplikaci pro Windows (x64) do jednoho souboru windows/out/RemoteApps.exe. Funguje i na Macu.
set -euo pipefail
cd "$(dirname "$0")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# Knihovna pro RDP se překládá v Dockeru, jen když chybí nebo je starší než její zdrojáky.
RDP=native/win-x64/remote_rdp.dll
if [[ ! -f $RDP || -n "$(find ../rdp/core ../rdp/vendor ../rdp/Cargo.toml ../rdp/Cargo.lock -type f -newer $RDP -print -quit)" ]]; then
    echo "==> $RDP chybí nebo je starší než zdrojáky, sestavuji"
    docker info >/dev/null 2>&1 || { echo "Knihovnu pro RDP sestaví rdp/build-windows.sh win-x64 a k tomu potřebuje spuštěný Docker." >&2; exit 1; }
    ../rdp/build-windows.sh win-x64
    # Skript nechává beze změny knihovnu, která vyšla stejně; čas říká, že odpovídá zdrojákům.
    touch $RDP
fi

rm -rf out
VERSION="$(date +%Y%m%d.%H%M)"
# Vlastnosti souboru ve Windows chtějí čísla do 65535 bez nul na začátku.
FILE_VERSION="$((10#${VERSION:0:4})).$((10#${VERSION:4:4})).$((10#${VERSION:9:4})).0"
dotnet publish src/RemoteApps.Win/RemoteApps.Win.csproj -c Release -p:DebugType=none -p:AppVersion="$VERSION" -p:AppFileVersion="$FILE_VERSION" -o out

# Program je jeden soubor, takže chybějící knihovna by se poznala až při připojení.
python3 -I - out/RemoteApps.exe $RDP artifacts.nosync/bin/RemoteApps.Win/release_win-x64/WebView2Loader.dll <<'PYTHON'
import os, sys
program, *libraries = sys.argv[1:]
content = open(program, "rb").read()
for library in libraries:
    if open(library, "rb").read() not in content:
        sys.exit(f"V {program} chybí {os.path.basename(library)}.")
home = os.path.expanduser("~")
if any(home.encode(encoding) in content for encoding in ("utf-8", "utf-16-le")):
    sys.exit(f"V {program} zůstala cesta do {home}.")
extra = sorted(set(os.listdir(os.path.dirname(program))) - {os.path.basename(program)})
if extra:
    sys.exit(f"Vedle programu zůstaly další soubory: {', '.join(extra)}")
print("Knihovny pro RDP a terminál jsou uvnitř.")
PYTHON
echo "Verze $VERSION"
ls -lh out
