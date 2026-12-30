#!/bin/bash
# Spustí testy převzatých balíčků souběžně (výchozí 4 najednou). Logy ukládá do složky $LOGS.
#   vendor/test.sh [balíček ...]
set -uo pipefail
cd "$(dirname "$0")/marionette/Packages"
export LOGS="${LOGS:-$(mktemp -d)}"
unset MARIONETTE_TEST_HOST   # bez živých testů po síti
export SWT_EXPERIMENTAL_MAXIMUM_PARALLELIZATION_WIDTH="${SWT_EXPERIMENTAL_MAXIMUM_PARALLELIZATION_WIDTH:-4}"
if [[ $# -gt 0 ]]; then list=("$@"); else
    list=(); for d in */Tests; do list+=("${d%/Tests}"); done
fi
one() {
    local start=$SECONDS
    if swift test --package-path "$1" >"$LOGS/$1.log" 2>&1; then r=OK; else r=CHYBA; fi
    echo "$r $1 ($((SECONDS - start)) s): $(grep -E 'Test run with' "$LOGS/$1.log" | tail -1)"
    [[ $r == OK ]]
}
export -f one
printf '%s\n' "${list[@]}" | xargs -P "${JOBS:-4}" -I{} bash -c 'one {}'
status=$?
echo "Logy: $LOGS"
exit $status
