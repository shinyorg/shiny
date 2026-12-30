#!/bin/bash
# Runs the smoke app in a Parallels VM from a Mac, without touching the screen:
#   tests/Shiny.Notifications.Smoke/run-vm.sh windows|linux
# Mirrors the working tree onto the VM's own disk (no bin/obj/.git), builds and runs it in the signed-in desktop
# session. Assumes ~/Desktop/dev is shared into the VM as "dev" (\\Mac\dev, /media/psf/dev) and the VM signs in at
# boot. Override the VM names with SMOKE_WINDOWS_VM / SMOKE_LINUX_VM.
set -euo pipefail

REPO_REL="${PWD#$HOME/Desktop/dev/}"
[ "$REPO_REL" != "$PWD" ] || { echo "run from the repo root under ~/Desktop/dev"; exit 1; }

case "${1:-}" in
  windows)
    VM="${SMOKE_WINDOWS_VM:-Windows 11}"
    WIN_REL="${REPO_REL//\//\\}"
    # no -macos workload exists on Windows
    prlctl exec "$VM" --current-user cmd /c "robocopy \\\\Mac\\dev\\$WIN_REL C:\\work\\shiny /MIR /XD bin obj .git node_modules /NFL /NDL /NJH /NJS /NP >nul & cd /d C:\\work\\shiny\\tests\\Shiny.Notifications.Smoke && dotnet build -p:MacOsTarget= -v:q -nologo && dotnet run --no-build"
    ;;
  linux)
    VM="${SMOKE_LINUX_VM:-Ubuntu}"
    # prlctl exec runs as root - run as the desktop user on its session bus
    prlctl exec "$VM" "sudo -u parallels bash -lc 'export DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/1000/bus XDG_RUNTIME_DIR=/run/user/1000; mkdir -p ~/work && rsync -a --delete --exclude bin --exclude obj --exclude .git --exclude node_modules /media/psf/dev/$REPO_REL/ ~/work/shiny/ && cd ~/work/shiny/tests/Shiny.Notifications.Smoke && dotnet build -p:AndroidTarget= -v:q -nologo && dotnet run --no-build'"
    ;;
  *)
    echo "usage: $0 windows|linux"; exit 1
    ;;
esac
