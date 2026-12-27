#!/bin/sh
# Offline companion for SpireAdvisor ManagedServer on macOS.
set -eu
cd "$(dirname "$0")"
arch=$(/usr/bin/uname -m)
if [ "$arch" = x86_64 ] && [ "$(/usr/sbin/sysctl -n hw.optional.arm64 2>/dev/null || true)" = 1 ]; then
    arch=arm64
fi
py="../runtime-$arch/bin/python3.11"
if [ -f "$py" ] && [ ! -L "$py" ] && [ ! -x "$py" ]; then
    /bin/chmod u+x "$py"
fi
if [ ! -x "$py" ]; then
    echo "[SA_STAGE] NO_PYTHON"
    echo "SpireAdvisor: check the bundled $arch runtime and its executable permissions." >&2
    exit 2
fi
export OMP_NUM_THREADS=2 MKL_NUM_THREADS=2 OPENBLAS_NUM_THREADS=2 VECLIB_MAXIMUM_THREADS=2
echo "[SA_STAGE] STARTING_SERVER"
exec "$py" -E -s -B -u -X utf8 -c '
import os, sys
args = sys.argv[1:]
if len(args) % 2:
    raise SystemExit("Expected option/value pairs from ManagedServer")
command = [sys.executable, "-E", "-s", "-B", "-u", "-X", "utf8", "advisor_server.py"]
for key, value in zip(args[::2], args[1::2]):
    if key == "--python":
        continue
    command.extend(["--host" if key == "--bind" else key, value])
os.execv(sys.executable, command)
' "$@"
