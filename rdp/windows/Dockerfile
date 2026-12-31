# Rust a mingw-w64 pro rdp/build-windows.sh.
FROM rust:1.101-slim-trixie
RUN apt-get update -qq && apt-get install -y -qq --no-install-recommends gcc-mingw-w64-x86-64 g++-mingw-w64-x86-64 binutils-mingw-w64-x86-64 cmake make nasm perl pkg-config libclang-dev >/dev/null
RUN rustup target add x86_64-pc-windows-gnu
