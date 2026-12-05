#!/usr/bin/env bash
# The launchers' shared half, run from a checkout: terrabuilder.sh (Linux) runs it directly,
# terrabuilder.cmd (Windows) through scripts/windows/launch.sh. $1 is the folder holding the
# launcher; the other arguments go to ./terrabuilder (none: the guided build).
#
# The Terraria, tModLoader and Mods folders there are copied into this checkout first (an empty
# one leaves the checkout's copy as it is), and Output/ is copied back afterwards, also when the
# build fails, so its logs reach the launcher's folder. A launcher inside the checkout itself
# copies nothing. When terrabuilder fails without saving a bug report zip, this saves one.
set -euo pipefail

here=${1:?usage: launch.sh <folder holding the launcher> [terrabuilder arguments]}
shift
repo=$(cd "$(dirname "$0")/.." && pwd -P)
here=$(cd "$here" && pwd -P)

if [ "$here" != "$repo" ]; then
    for name in Terraria tModLoader Mods Output; do
        mkdir -p "$here/$name"
    done
    for name in Terraria tModLoader Mods; do
        if [ -n "$(ls -A "$here/$name")" ]; then
            echo "Copying $name into $repo/$name"
            # -L copies what links and junctions point to, such as a linked Workshop folder.
            rsync -rtL --delete "$here/$name/" "$repo/$name/" ||
                echo "warning: copying $name was incomplete; the build uses what was copied"
        fi
    done
    # Messages name the copy of Output/ next to the launcher, which is where the user looks.
    export TERRABUILDER_LAUNCHER_DIR=$here
fi

started=$(mktemp)
status=0
(cd "$repo" && ./terrabuilder "$@") || status=$?
# 130: the user pressed Ctrl+C, which is no failure to report.
if [ "$status" -ne 0 ] && [ "$status" -ne 130 ] &&
    [ -z "$(find "$repo/Output" -maxdepth 1 -name 'terrabuilder-report-*.zip' -newer "$started" 2>/dev/null)" ]; then
    echo
    echo "terrabuilder stopped with exit code $status; saving a report for bug reports."
    (cd "$repo" && ./terrabuilder report) || echo "Saving the report failed. If you need help, send the Output/logs folder."
fi
rm -f "$started"

if [ "$here" != "$repo" ] && [ -d "$repo/Output" ]; then
    echo "Copying Output back to $here/Output"
    rsync -rtL --delete "$repo/Output/" "$here/Output/"
fi
exit "$status"
