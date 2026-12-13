#!/bin/sh
set -eu
exec /usr/bin/python3 -I -B -S "$(dirname -- "$0")/linux/launcher.py" "$@"
