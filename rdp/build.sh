#!/bin/bash
# Sestaví RDP knihovnu pro Mac, iPhone, iPad a simulátor a zabalí ji do RemoteRDP.xcframework.
# Potřebuje Rust s cíli aarch64-apple-ios a aarch64-apple-ios-sim. Opakované spuštění je rychlé.
set -euo pipefail
cd "$(dirname "$0")"
export PATH="$HOME/.cargo/bin:$PATH"
OUTPUT=../apple/Packages/RdpBackend/RemoteRDP.xcframework
STAMP=../apple/Packages/RdpBackend/RemoteRDP.stamp
export MACOSX_DEPLOYMENT_TARGET=26.0 IPHONEOS_DEPLOYMENT_TARGET=26.0
# Jinak by v hotové aplikaci zůstaly cesty do domovské složky, a tím jméno účtu na tomto Macu.
export CARGO_ENCODED_RUSTFLAGS="--remap-path-prefix=$HOME=/build" CFLAGS="-ffile-prefix-map=$HOME=/build"

arguments=()
for target in aarch64-apple-darwin aarch64-apple-ios aarch64-apple-ios-sim; do
    echo "==> $target"
    cargo build --release --locked -p remote-rdp --target "$target"
    arguments+=(-library "target/$target/release/libremote_rdp.a" -headers core/include)
done
state="$(cat target/*/release/libremote_rdp.a core/include/* | shasum -a 256)"
if [[ -d "$OUTPUT" && "$(cat "$STAMP" 2>/dev/null)" == "$state" ]]; then
    echo "RemoteRDP.xcframework je aktuální."
    exit 0
fi
rm -rf "$OUTPUT"
xcodebuild -create-xcframework "${arguments[@]}" -output "$OUTPUT" >/dev/null
echo "$state" >"$STAMP"
du -sh "$OUTPUT"
