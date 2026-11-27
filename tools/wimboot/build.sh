#!/bin/sh
# Builds the patched wimboot and the WinPE helper inside the WSL build distro.
#   $1 = wimboot-2.9.0 source tarball, $2 = repo root (as a /mnt/... path)
set -eu
TARBALL="$1"
REPO="$2"
WORK="${WORK:-$HOME/mb-build}"
rm -rf "$WORK"; mkdir -p "$WORK"
tar -xzf "$TARBALL" -C "$WORK"
SRC="$WORK/wimboot-2.9.0/src"

python3 "$REPO/tools/wimboot/apply_patch.py" "$SRC"
make -C "$SRC" wimboot.x86_64
OUT="$REPO/.downloads/native-build"
mkdir -p "$OUT"
cp "$SRC/wimboot.x86_64" "$OUT/wimboot"
echo "wimboot (patched) -> .downloads/native-build/wimboot"

# WinPE helper (x64 and x86 for 32-bit Windows ISOs)
x86_64-w64-mingw32-gcc -municode -Os -s -Wall -Werror -Wl,--no-insert-timestamp -o "$OUT/mbmount.exe" "$REPO/src/native/mbmount/mbmount.c"
i686-w64-mingw32-gcc -municode -Os -s -Wall -Werror -Wl,--no-insert-timestamp -o "$OUT/mbmount32.exe" "$REPO/src/native/mbmount/mbmount.c"
echo "mbmount.exe / mbmount32.exe -> .downloads/native-build/"
