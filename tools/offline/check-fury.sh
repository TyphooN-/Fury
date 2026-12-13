#!/usr/bin/bash
# Holder-run: tools/offline/check-fury.sh [absolute-private-copy-directory]
# Select the private copy root, GOGame, or GOGame/ScriptFinalRelease. Never use sudo.
if [[ ${BASH_SOURCE[0]} != "$0" ]]; then
    printf '%s\n' 'Run this script directly; do not source it.' >&2
    return 2
fi
set -eu
refuse() { printf 'CHECK_REFUSED %s\n' "$1" >&2; exit 2; }
[[ $EUID != 0 && ${HOME:-} == /* ]] || refuse USER_CONTEXT
(( $# <= 1 )) || refuse USAGE
if (( $# )); then
    selected=$1
else
    [[ -t 0 ]] || refuse PATH_REQUIRED
    printf 'Private copy: paste the absolute path to ScriptFinalRelease (blank cancels): ' >&2
    IFS= read -r selected || refuse CANCELLED
    [[ -n $selected ]] || refuse CANCELLED
    # Accept a single enclosing quote pair, never shell-evaluate pasted text.
    case $selected in
        \"*\"|\'*\') selected=${selected:1:-1} ;;
    esac
fi
case $selected in '~/'*) selected=$HOME/${selected:2} ;; esac
[[ $selected == /* && $selected != *[[:cntrl:]]* && /$selected/ != */../* && /$selected/ != */./* ]] || refuse USAGE
while [[ $selected == */ ]]; do selected=${selected%/}; done
[[ -n $selected ]] || refuse USAGE
case $selected in
    */GOGame/ScriptFinalRelease) root=${selected%/GOGame/ScriptFinalRelease} ;;
    */GOGame) root=${selected%/GOGame} ;;
    */ScriptFinalRelease) refuse WRONG_DIRECTORY ;;
    *) root=$selected ;;
esac
[[ -n $root ]] || refuse USAGE
here=$(CDPATH= cd -P -- "$(/usr/bin/dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
checker="$here/check.py"
pin=edba0b4ab4f539653047b930c6f82d8688cc86d10cb13f52690d9bcbf301dea0
[[ -f $checker && ! -L $checker && -O $checker ]] || refuse CHECKER_INTEGRITY
actual=$(/usr/bin/sha256sum 2>/dev/null < "$checker") || refuse CHECKER_INTEGRITY
[[ ${actual%% *} == "$pin" ]] || refuse CHECKER_INTEGRITY
check_directory() {
    [[ ! -L $1 ]] || refuse DIRECTORY_SYMLINK
    [[ -d $1 ]] || refuse "$2"
    [[ -x $1 ]] || refuse DIRECTORY_ACCESS
}
check_directory "$root" COPY_ROOT_UNAVAILABLE
check_directory "$root/GOGame" GOGAME_UNAVAILABLE
folder="$root/GOGame/ScriptFinalRelease"
check_directory "$folder" SCRIPT_DIR_UNAVAILABLE
cd -P -- "$folder" 2>/dev/null || refuse DIRECTORY_ACCESS
exec /usr/bin/python3 -I -B -S "$checker" --check-private-copy
