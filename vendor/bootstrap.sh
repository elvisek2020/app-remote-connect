#!/bin/bash
# Stáhne zdrojové kódy třetích stran v pevně daných commitech a sestaví OpenSSL.xcframework.
# Spouštěj po naklonování repozitáře; opakované spuštění nic zbytečně nestahuje.
set -euo pipefail
cd "$(dirname "$0")/marionette"

fetch() { # cesta url commit [oprava]
    local dir="$1" url="$2" sha="$3" patch="${4:+$PWD/$4}"
    if [[ "$(git -C "$dir" rev-parse HEAD 2>/dev/null || true)" == "$sha" && -d "$dir/.git" ]] \
        && { [[ -z "$patch" ]] || git -C "$dir" apply -R --check "$patch" 2>/dev/null; }; then
        echo "==> $dir je aktuální"; return
    fi
    echo "==> $dir"
    rm -rf "$dir"; mkdir -p "$dir"
    git -C "$dir" init -q
    git -C "$dir" remote add origin "$url"
    git -C "$dir" fetch -q --depth 1 origin "$sha"
    git -C "$dir" checkout -q FETCH_HEAD
    [[ -z "$patch" ]] || git -C "$dir" apply "$patch"
}
fetch ThirdParty/openssl https://github.com/openssl/openssl.git 938b2b47eb2a7c2d12fd0f23aa14b560249883ca
fetch Packages/SwiftSRTP/Sources/CLibSRTP/libsrtp https://github.com/cisco/libsrtp.git 448c27f9d976330f42f000000d6a0719b63dd073
fetch Packages/SwiftSSH2/Sources/CLibSSH2/libssh2 https://github.com/libssh2/libssh2.git b3c04ffb4b1c43783435e649350ab1de747f0bc7 Patches/libssh2.patch
Scripts/build-deps.sh
