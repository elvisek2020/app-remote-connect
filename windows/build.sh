#!/bin/bash
# Sestaví aplikaci pro Windows (x64) do jednoho souboru windows/out/RemoteApps.exe. Funguje i na Macu.
set -euo pipefail
cd "$(dirname "$0")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
rm -rf out
dotnet publish src/RemoteApps.Win/RemoteApps.Win.csproj -c Release -p:DebugType=none -o out
ls -lh out
