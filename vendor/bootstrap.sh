#!/bin/bash
# Stáhne zdrojové kódy třetích stran v pevně daných commitech a sestaví OpenSSL.xcframework.
# Spouštěj po naklonování repozitáře; opakované spuštění nic zbytečně nestahuje.
set -euo pipefail
cd "$(dirname "$0")/marionette"

fetch() { # cesta url commit
    local dir="$1" url="$2" sha="$3"
    if [[ "$(git -C "$dir" rev-parse HEAD 2>/dev/null || true)" == "$sha" && -d "$dir/.git" ]]; then
        echo "==> $dir je aktuální"; return
    fi
    echo "==> $dir"
    rm -rf "$dir"; mkdir -p "$dir"
    git -C "$dir" init -q
    git -C "$dir" remote add origin "$url"
    git -C "$dir" fetch -q --depth 1 origin "$sha"
    git -C "$dir" checkout -q FETCH_HEAD
}
fetch ThirdParty/openssl https://github.com/openssl/openssl.git c8bd5a57108599ac650bbae77fcabe3109dab2e8
fetch Packages/SwiftSRTP/Sources/CLibSRTP/libsrtp https://github.com/cisco/libsrtp.git 448c27f9d976330f42f000000d6a0719b63dd073
fetch Packages/SwiftSSH2/Sources/CLibSSH2/libssh2 https://github.com/libssh2/libssh2.git a312b43325e3383c865a87bb1d26cb52e3292641
Scripts/build-deps.sh
