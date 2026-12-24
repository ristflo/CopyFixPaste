#!/bin/bash
# Tests the Linux app end to end in a GNOME session of its own, which has no screen: a script presses the shortcut,
# and the app copies, rewrites and pastes in a real editor. A small server stands in for the AI model.
#
#   tests/linux-desktop/run.sh [folder for the runs]
#
# The session has its own home folder, runtime folder and bus, so the user's desktop, settings, permissions and
# clipboard are not touched. It needs Ubuntu's normal GNOME desktop and the .NET SDK, and no root. Every run gets a new
# folder in the folder for the runs (default: artifacts/linux-desktop) and leaves its logs there. Nothing is deleted.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
repository=$(cd "$here/../.." && pwd)
runs=${1:-$repository/artifacts/linux-desktop}
mkdir -p "$runs"
# Short, because the path of a Wayland socket may have at most 107 characters.
work=$(mktemp -d "$(realpath "$runs")/$(date +%m%d-%H%M)-XXX")
mkdir "$work/home" "$work/run" "$work/logs"
chmod 700 "$work/run"

dotnet build "$repository/Linux/CopyFixPaste.Linux.csproj" --verbosity quiet

# Nothing else from the user's environment: DISPLAY or the bus address would lead into their session.
set +e
env -i PATH=/usr/bin:/bin LANG=C.UTF-8 USER="$USER" LOGNAME="$USER" \
    HOME="$work/home" XDG_RUNTIME_DIR="$work/run" XDG_SESSION_TYPE=wayland XDG_CURRENT_DESKTOP=ubuntu:GNOME \
    XDG_DATA_DIRS=/usr/share/ubuntu:/usr/local/share:/usr/share LIBGL_ALWAYS_SOFTWARE=1 \
    WAYLAND_DISPLAY=wl-test REPOSITORY="$repository" LOGS="$work/logs" \
    timeout --kill-after=10 300 dbus-run-session -- bash "$here/session.sh" 2>"$work/logs/session.log"
result=$?
echo "Logs: $work/logs"
exit $result
