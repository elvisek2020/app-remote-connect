#!/bin/bash
# Podpis aplikace pro Windows. Aplikace podle něj pozná, že nová verze je od stejného autora, a jinou nenainstaluje.
#   sign.sh <RemoteApps.exe> <verze> <kam zapsat podpis>   podepíše a hned ověří veřejným klíčem, který je v aplikaci
#   sign.sh new-key                                        založí klíč; jen jednou, další by vydané aplikace nepřijaly
# Tajná část klíče je v Klíčence tohohle Macu a nikam jinam se nezapisuje. Veřejná je v signing-key.pub.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")" && pwd)"
PUBLIC="$ROOT/signing-key.pub" SERVICE=cz.elvisek.remoteapps.windows-signing ACCOUNT=RemoteApps
OPENSSL=/usr/bin/openssl
umask 077

if [[ "${1:-}" == new-key ]]; then
    [[ ! -e "$PUBLIC" ]] || { echo "Klíč už existuje ($PUBLIC). S novým by vydané aplikace další verze odmítly." >&2; exit 1; }
    ! security find-generic-password -s $SERVICE -a $ACCOUNT >/dev/null 2>&1 || { echo "V Klíčence už klíč $SERVICE je, nic neměním." >&2; exit 1; }
    private="$($OPENSSL ecparam -name prime256v1 -genkey -noout | $OPENSSL pkcs8 -topk8 -nocrypt -outform DER | base64 | tr -d '\n')"
    public="$(base64 -D <<<"$private" | $OPENSSL pkey -inform DER -pubout -outform DER | base64 | tr -d '\n')"
    # Přes vstup, ne v parametrech: ty vidí každý program na tomhle Macu. Prázdné -T: bez něj by klíč přečetl bez ptaní každý, kdo spustí security.
    security -i <<<"add-generic-password -s $SERVICE -a $ACCOUNT -T \"\" -l \"RemoteApps: podpis aplikace pro Windows\" -w $private" >/dev/null
    [[ "$(security find-generic-password -s $SERVICE -a $ACCOUNT -w)" == "$private" ]] || { echo "Klíč se do Klíčenky neuložil." >&2; exit 1; }
    (umask 022; echo "$public" >"$PUBLIC")
    echo "Klíč je v Klíčence, veřejná část v $PUBLIC."
    exit 0
fi

[[ $# -eq 3 && -f "$1" ]] || { sed -n '2,4p' "$0" >&2; exit 2; }
[[ "$2" =~ ^[0-9]{8}\.[0-9]{4}$ ]] || { echo "Verze $2 nemá tvar RRRRMMDD.HHMM." >&2; exit 1; }
WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT
# Verze je uvnitř podpisu, aby nešlo starší program vydávat za novější.
printf 'remoteapps-windows/1\n%s\n%s\n%s\n' "$2" "$(stat -f %z "$1")" "$(shasum -a 256 "$1" | cut -d' ' -f1)" >"$WORK/text"
# Jen jednou, macOS se na každé čtení může zeptat.
private="$(security find-generic-password -s $SERVICE -a $ACCOUNT -w 2>/dev/null)" || { echo "Podpisový klíč $SERVICE v Klíčence chybí, nebo jsi k němu nepovolil přístup." >&2; exit 1; }
$OPENSSL dgst -sha256 -sign <(printf '%s' "$private" | base64 -D | $OPENSSL pkey -inform DER) -out "$WORK/podpis" "$WORK/text"
$OPENSSL dgst -sha256 -verify <(base64 -D <"$PUBLIC" | $OPENSSL pkey -pubin -inform DER) -signature "$WORK/podpis" "$WORK/text" >/dev/null ||
    { echo "Klíč v Klíčence nepatří k signing-key.pub, aplikace by podpis odmítla." >&2; exit 1; }
(umask 022; { cat "$WORK/text"; base64 <"$WORK/podpis" | tr -d '\n'; echo; } >"$3")
echo "Podepsáno: verze $2"
