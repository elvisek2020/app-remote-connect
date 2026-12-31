#!/bin/bash
# Sestaví RDP knihovnu pro Windows (x64) v Dockeru a pro testy na Macu i dylib. Opakované spuštění je rychlé.
#   build-windows.sh          obojí
#   build-windows.sh win-x64  jen DLL
set -euo pipefail
cd "$(dirname "$0")"
OUTPUT=../windows/native
IMAGE=remoteapps-rust-windows

if [[ "${1:-osx-arm64}" == osx-arm64 && "$(uname)" == Darwin ]]; then
    echo "==> osx-arm64"
    export PATH="$HOME/.cargo/bin:$PATH" MACOSX_DEPLOYMENT_TARGET=26.0
    # Druh knihovny se mění jen tady, aby aplikace pro Apple dál dostávala statickou.
    cargo rustc --release --locked -p remote-rdp --lib --target aarch64-apple-darwin --crate-type cdylib
    mkdir -p "$OUTPUT/osx-arm64"
    cp target/aarch64-apple-darwin/release/libremote_rdp.dylib "$OUTPUT/osx-arm64/"
fi

if [[ "${1:-win-x64}" == win-x64 ]]; then
    echo "==> win-x64"
    docker build -q -t $IMAGE windows >/dev/null
    mkdir -p "$OUTPUT/win-x64"
    docker run --rm --name ra-rdp-build -v "$PWD:/src:ro" -v "$PWD/$OUTPUT/win-x64:/out" \
        -v ra-rust-target:/target -v ra-rust-cargo:/usr/local/cargo/registry -w /src \
        -e CARGO_TARGET_DIR=/target -e CARGO_PROFILE_RELEASE_STRIP=symbols -e RUSTFLAGS="--remap-path-prefix=/usr/local/cargo/registry/src= --remap-path-prefix=/src=rdp" $IMAGE bash -euc '
        cargo rustc --release --locked -p remote-rdp --lib --target x86_64-pc-windows-gnu --crate-type cdylib
        dll=/target/x86_64-pc-windows-gnu/release/remote_rdp.dll
        tool=x86_64-w64-mingw32-objdump
        # Aplikace je jeden soubor: knihovna smí chtít jen to, co má každá instalace Windows 10.
        known="advapi32 api-ms-win-core-synch-l1-2-0 api-ms-win-core-winrt-error-l1-1-0 bcrypt bcryptprimitives combase comctl32 crypt32 dnsapi iphlpapi kernel32 msvcrt ncrypt ntdll ole32 oleaut32 secur32 shell32 user32 userenv ws2_32"
        for name in $($tool -p $dll | sed -n "s/.*DLL Name: //p" | tr A-Z a-z | sort -u); do
            [[ " $known " == *" ${name%.dll} "* ]] || { echo "Nečekaná závislost: $name" >&2; exit 1; }
        done
        for flag in HIGH_ENTROPY_VA DYNAMIC_BASE NX_COMPAT; do
            $tool -p $dll | grep -q "$flag" || { echo "Chybí ochrana paměti $flag" >&2; exit 1; }
        done
        # Zkopírovat jen změnu, ať se kvůli stejné knihovně nesestavuje aplikace znovu.
        cmp -s $dll /out/remote_rdp.dll || cp $dll /out/'
fi
