#!/bin/bash
# Runs inside the bus of run.sh: starts the GNOME session without a screen, then the tests.
dbus-update-activation-environment WAYLAND_DISPLAY XDG_RUNTIME_DIR XDG_CURRENT_DESKTOP XDG_SESSION_TYPE XDG_DATA_DIRS HOME
gsettings set org.gnome.shell welcome-dialog-last-shown-version 999
gsettings set org.gnome.TextEditor restore-session false
gnome-shell --headless --no-x11 --wayland-display="$WAYLAND_DISPLAY" --virtual-monitor 1280x800 >"$LOGS/gnome-shell.log" 2>&1 &
shell=$!
python3 "$(dirname "$0")/desktop_test.py"
result=$?
kill $shell
wait $shell 2>/dev/null
exit $result
