#!/bin/bash
# Klient pro Windows proti náhradnímu Macu přes TCP: všechny scénáře a pak opakovaná přihlášení.
#   test.sh              obojí; počet přihlášení mění LOGINS (100, 0 = vynechat), sestavení CONFIGURATION (Release)
#   test.sh <příkaz>     jen spustí server, příkaz s jeho proměnnými a server zase ukončí
set -euo pipefail
cd "$(dirname "$0")"
WINDOWS="$(cd ../../windows && pwd)"
CONFIGURATION="${CONFIGURATION:-Release}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

started="$(REMOTEAPPS_STANDIN_PORT="${REMOTEAPPS_STANDIN_PORT:-0}" REMOTEAPPS_STANDIN_OWNER=$$ ./serve.sh)"
while IFS= read -r line; do export "${line?}"; done <<<"$started"
trap './serve.sh stop "$REMOTEAPPS_STANDIN_PORT"' EXIT
export RFB_PASSWORD="$REMOTEAPPS_STANDIN_PASSWORD"

if [[ $# -gt 0 ]]; then "$@"; exit; fi
dotnet test "$WINDOWS/tests/Rfb.Core.Tests/Rfb.Core.Tests.csproj" -c "$CONFIGURATION" --filter "FullyQualifiedName~StandInInteropTests"
if [[ "${LOGINS:=100}" -gt 0 ]]; then
    dotnet run --project "$WINDOWS/src/Rfb.Cli" -c "$CONFIGURATION" -- logins "127.0.0.1:$REMOTEAPPS_STANDIN_PORT" --user "$REMOTEAPPS_STANDIN_USER" --count "$LOGINS"
fi
