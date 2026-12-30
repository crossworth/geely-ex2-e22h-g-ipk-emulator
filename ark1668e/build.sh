#!/bin/sh
set -eu

release=qemu-10.0.12

usage() {
    printf 'Usage: %s path/to/%s.tar.xz\n' "$0" "$release"
    printf 'Build the IPK QEMU executable from the upstream source archive.\n'
}

if [ "$#" -eq 1 ] && [ "$1" = --help ]; then
    usage
    exit 0
fi
if [ "$#" -ne 1 ] || [ -z "$1" ]; then
    usage >&2
    exit 2
fi
archive=$1
if [ ! -f "$archive" ] || [ ! -r "$archive" ]; then
    printf 'Cannot read QEMU source archive: %s\n' "$archive" >&2
    exit 1
fi

module_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
emulator_dir=$(dirname "$module_dir")
output="$emulator_dir/work/ark-qemu/qemu-system-arm"

build_python=${IPK_BUILD_PYTHON:-}
if [ -z "$build_python" ]; then
    for candidate in python3.14 python3.13 python3.12 python3.11 python3; do
        if command -v "$candidate" >/dev/null 2>&1; then
            build_python=$(command -v "$candidate")
            break
        fi
    done
fi
if [ -z "$build_python" ] ||
    ! "$build_python" -c 'import sys; sys.exit(sys.version_info < (3, 11))'; then
    echo 'QEMU build requires Python 3.11 or later. Set IPK_BUILD_PYTHON to its path.' >&2
    exit 1
fi
fdt_prefix=${IPK_FDT_PREFIX:-$(pkg-config --variable=prefix libfdt || true)}
if [ -z "$fdt_prefix" ]; then
    echo 'Install libfdt or set IPK_FDT_PREFIX to its prefix.' >&2
    exit 1
fi

scratch=$(mktemp -d /tmp/ipk-ark-build.XXXXXX)
trap 'rm -rf "$scratch"' EXIT
tar -xJf "$archive" -C "$scratch"
source_dir="$scratch/$release"
patch -d "$source_dir" -p1 < "$module_dir/qemu-ipk.patch"
cp "$module_dir/dw-mshc.c" "$source_dir/hw/sd/ipk-dw-mshc.c"
for file in startup.c gpio.c ecspi.c axi-dmac.c axi-dmac.h i2s.c i2s.h \
            lcdc.c axi-scale.c yuv.c yuv.h vdec.c vdec-jpeg.c vdec-jpeg.h \
            mali.c mali.h mali-vs.c mali-plbu.c mali-raster.c mali-fragment.c mali-fragment.h \
            vdec-h264.c vdec-h264.h vdec-vt.c vdec-vt.h; do
    cp "$module_dir/$file" "$source_dir/hw/arm/ipk-$file"
done
cp "$module_dir/musb.c" "$source_dir/hw/usb/ipk-musb.c"

if [ "$(uname -s)" = Darwin ]; then
    set -- --enable-coreaudio --enable-cocoa
else
    set --
fi
mkdir "$scratch/build"
(
    cd "$scratch/build"
    "$source_dir/configure" --target-list=arm-softmmu --python="$build_python" \
        --without-default-features --disable-docs --disable-download --enable-fdt \
        --enable-tcg --enable-system --enable-pixman --disable-user "$@" \
        --extra-cflags="-I$fdt_prefix/include" --extra-ldflags="-L$fdt_prefix/lib"
    ninja -j "${IPK_BUILD_JOBS:-8}" qemu-system-arm
)
mkdir -p "$(dirname "$output")"
staged=$(mktemp "$(dirname "$output")/.qemu-system-arm.XXXXXX")
trap 'rm -rf "$scratch"; rm -f "$staged"' EXIT
cp "$scratch/build/qemu-system-arm" "$staged"
chmod 755 "$staged"
mv -f "$staged" "$output"
printf 'Built %s\n' "$output"
