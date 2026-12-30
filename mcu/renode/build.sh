#!/bin/sh
set -eu

if [ "$#" -ne 4 ]; then
    printf 'Usage: %s Renode.app infrastructure.tar.gz tlib.tar.gz output.app\n' "$0" >&2
    exit 2
fi

here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
stock=$(CDPATH= cd -- "$1" && pwd)
portable="$stock/Contents/MacOS"
output=$4
if [ ! -f "$portable/platform-lib/osx-arm64/translate-arm-m-le.so" ]; then
    echo 'Expected a portable Renode.app for macOS ARM64.' >&2
    exit 1
fi
if [ -e "$output" ] || [ -L "$output" ]; then
    printf 'Choose a new output path. %s already exists.\n' "$output" >&2
    exit 1
fi

scratch=$(mktemp -d "${TMPDIR:-/tmp}/ipk-renode.XXXXXXXX")
trap 'rm -rf "$scratch"' EXIT

# Verify the managed assembly version before building the native CPU library.
dotnet build "$here/PatchRenodeClock.csproj" -c Release -p:RenodeDir="$portable" \
    --artifacts-path "$scratch/artifacts" --output "$scratch/patcher"
dotnet "$scratch/patcher/PatchRenodeClock.dll" "$portable/Infrastructure.dll" "$scratch/Infrastructure.dll"

core="$scratch/src/Emulator/Cores"
tar -xzf "$2" -C "$scratch" --strip-components 1
tar -xzf "$3" -C "$core/tlib" --strip-components 1
# Later patches depend on the earlier changes to the translator.
for change in flash fpu dwt dwt-data debug vector-catch debug-registers \
              debug-step dwt-halt dwt-faulted-transfer dwt-stack-accesses fpb \
              exception-event dwt-exception-trace dwt-trace-pc late-arrival mmio-timing; do
    patch -d "$core/tlib" -p1 < "$here/renode-tlib-$change.patch"
done
cmake -S "$core" -B "$scratch/build" -G Ninja -DTARGET_ARCH=arm-m -DCMAKE_BUILD_TYPE=Release
cmake --build "$scratch/build" --parallel 2

cp -R "$stock" "$scratch/Renode.app"
target="$scratch/Renode.app/Contents/MacOS"
cp "$scratch/Infrastructure.dll" "$target/"
cp "$scratch/build/tlib/translate-arm-m-le.so" "$target/platform-lib/osx-arm64/"
mkdir -p "$(dirname -- "$output")"
mv "$scratch/Renode.app" "$output"
printf 'Built %s/Contents/MacOS/renode\n' "$output"
