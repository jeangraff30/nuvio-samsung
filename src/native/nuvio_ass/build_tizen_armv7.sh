#!/usr/bin/env bash
set -euo pipefail

# Cross-compila libnuvio_ass.so (ARMv7 32-bit SOFTFP + NEON, ABI oficial do Tizen) no WSL/Linux
# e copia o resultado para ../../Nuvio.Tizen.Poc/lib/libnuvio_ass.so
#
# IMPORTANTE: Tizen 32-bit (armv7l) usa ABI softfp (arm-linux-gnueabi), NÃO hard-float (gnueabihf)!
# Pré-requisitos no Ubuntu/Debian WSL:
#   sudo apt-get update
#   sudo apt-get install -y gcc-arm-linux-gnueabi g++-arm-linux-gnueabi \
#       meson ninja-build pkg-config curl tar xz-utils

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WORK_DIR="${SCRIPT_DIR}/.build_armv7_softfp"
SRC_CACHE="${SCRIPT_DIR}/.build_armv7/src"
PREFIX="${WORK_DIR}/prefix"
OUT_SO="${SCRIPT_DIR}/../../Nuvio.Tizen.Poc/lib/libnuvio_ass.so"

FREETYPE_VER="2.13.3"
FRIBIDI_VER="1.0.16"
HARFBUZZ_VER="10.1.0"
LIBASS_VER="0.17.3"

mkdir -p "${WORK_DIR}/src" "${PREFIX}" "$(dirname "${OUT_SO}")"

export CC=arm-linux-gnueabi-gcc
export CXX=arm-linux-gnueabi-g++
export AR=arm-linux-gnueabi-ar
export RANLIB=arm-linux-gnueabi-ranlib
export STRIP=arm-linux-gnueabi-strip
export CFLAGS="-O3 -ftree-vectorize -fPIC -march=armv7-a -mfpu=neon -mfloat-abi=softfp"
export CXXFLAGS="${CFLAGS}"
export PKG_CONFIG_LIBDIR="${PREFIX}/lib/pkgconfig:${PREFIX}/lib/arm-linux-gnueabi/pkgconfig"
export PKG_CONFIG_PATH="${PKG_CONFIG_LIBDIR}"

CROSS_FILE="${WORK_DIR}/armv7-softfp-cross.ini"
cat > "${CROSS_FILE}" <<EOF
[binaries]
c = 'arm-linux-gnueabi-gcc'
cpp = 'arm-linux-gnueabi-g++'
ar = 'arm-linux-gnueabi-ar'
strip = 'arm-linux-gnueabi-strip'
pkg-config = 'pkg-config'

[host_machine]
system = 'linux'
cpu_family = 'arm'
cpu = 'armv7-a'
endian = 'little'

[built-in options]
c_args = ['-O3', '-ftree-vectorize', '-fPIC', '-march=armv7-a', '-mfpu=neon', '-mfloat-abi=softfp']
cpp_args = ['-O3', '-ftree-vectorize', '-fPIC', '-march=armv7-a', '-mfpu=neon', '-mfloat-abi=softfp']
EOF

download_extract() {
    local url="$1"
    local archive="$2"
    local dir="$3"
    if [ -d "${WORK_DIR}/src/${dir}" ]; then
        return
    fi
    if [ -d "${SRC_CACHE}/${dir}" ]; then
        echo "==> Reaproveitando fontes já baixadas de ${dir}..."
        cp -a "${SRC_CACHE}/${dir}" "${WORK_DIR}/src/${dir}"
        return
    fi
    echo "==> Baixando ${dir}..."
    curl -fL "${url}" -o "${WORK_DIR}/${archive}"
    tar -xf "${WORK_DIR}/${archive}" -C "${WORK_DIR}/src"
}

# 1. FreeType (static, sem deps externas)
download_extract \
    "https://download.savannah.gnu.org/releases/freetype/freetype-${FREETYPE_VER}.tar.xz" \
    "freetype.tar.xz" "freetype-${FREETYPE_VER}"
if [ ! -f "${PREFIX}/lib/libfreetype.a" ]; then
    echo "==> Compilando FreeType ${FREETYPE_VER} (softfp)..."
    rm -rf "${WORK_DIR}/build-freetype"
    meson setup "${WORK_DIR}/build-freetype" "${WORK_DIR}/src/freetype-${FREETYPE_VER}" \
        --cross-file "${CROSS_FILE}" --prefix "${PREFIX}" --default-library=static --buildtype=release \
        -Dbrotli=disabled -Dbzip2=disabled -Dharfbuzz=disabled -Dpng=disabled -Dzlib=disabled -Dtests=disabled
    ninja -C "${WORK_DIR}/build-freetype" install
fi

# 2. FriBidi (static)
download_extract \
    "https://github.com/fribidi/fribidi/releases/download/v${FRIBIDI_VER}/fribidi-${FRIBIDI_VER}.tar.xz" \
    "fribidi.tar.xz" "fribidi-${FRIBIDI_VER}"
if [ ! -f "${PREFIX}/lib/libfribidi.a" ]; then
    echo "==> Compilando FriBidi ${FRIBIDI_VER} (softfp)..."
    rm -rf "${WORK_DIR}/build-fribidi"
    meson setup "${WORK_DIR}/build-fribidi" "${WORK_DIR}/src/fribidi-${FRIBIDI_VER}" \
        --cross-file "${CROSS_FILE}" --prefix "${PREFIX}" --default-library=static --buildtype=release \
        -Ddocs=false -Dbin=false -Dtests=false
    ninja -C "${WORK_DIR}/build-fribidi" install
fi

# 3. HarfBuzz (static)
download_extract \
    "https://github.com/harfbuzz/harfbuzz/releases/download/${HARFBUZZ_VER}/harfbuzz-${HARFBUZZ_VER}.tar.xz" \
    "harfbuzz.tar.xz" "harfbuzz-${HARFBUZZ_VER}"
if [ ! -f "${PREFIX}/lib/libharfbuzz.a" ]; then
    echo "==> Compilando HarfBuzz ${HARFBUZZ_VER} (softfp)..."
    rm -rf "${WORK_DIR}/build-harfbuzz"
    meson setup "${WORK_DIR}/build-harfbuzz" "${WORK_DIR}/src/harfbuzz-${HARFBUZZ_VER}" \
        --cross-file "${CROSS_FILE}" --prefix "${PREFIX}" --default-library=static --buildtype=release \
        -Dfreetype=enabled -Dglib=disabled -Dgobject=disabled -Dcairo=disabled -Dicu=disabled \
        -Dtests=disabled -Ddocs=disabled -Dutilities=disabled
    ninja -C "${WORK_DIR}/build-harfbuzz" install
fi

# 4. libass (static, sem fontconfig)
download_extract \
    "https://github.com/libass/libass/releases/download/${LIBASS_VER}/libass-${LIBASS_VER}.tar.xz" \
    "libass.tar.xz" "libass-${LIBASS_VER}"
if [ ! -f "${PREFIX}/lib/libass.a" ]; then
    echo "==> Compilando libass ${LIBASS_VER} (softfp)..."
    rm -rf "${WORK_DIR}/build-libass"
    meson setup "${WORK_DIR}/build-libass" "${WORK_DIR}/src/libass-${LIBASS_VER}" \
        --cross-file "${CROSS_FILE}" --prefix "${PREFIX}" --default-library=static --buildtype=release \
        -Dfontconfig=disabled -Ddirectwrite=disabled -Dcoretext=disabled -Dasm=disabled \
        -Drequire-system-font-provider=false -Dtest=false
    ninja -C "${WORK_DIR}/build-libass" install
fi

# 5. Compila wrapper em C puro e linka libnuvio_ass.so autocontida (softfp ARMv7 + NEON)
echo "==> Compilando nuvio_ass.c e linkando ${OUT_SO} (softfp)..."
${CC} -c -fPIC -O3 -ftree-vectorize -march=armv7-a -mfpu=neon -mfloat-abi=softfp \
    -fvisibility=hidden \
    -I"${PREFIX}/include" \
    "${SCRIPT_DIR}/nuvio_ass.c" \
    -o "${WORK_DIR}/nuvio_ass.o"

${CXX} -shared -fPIC -O2 -march=armv7-a -mfpu=neon -mfloat-abi=softfp \
    -Wl,--exclude-libs,ALL \
    "${WORK_DIR}/nuvio_ass.o" \
    -Wl,--start-group \
    "${PREFIX}/lib/libass.a" \
    "${PREFIX}/lib/libharfbuzz.a" \
    "${PREFIX}/lib/libfreetype.a" \
    "${PREFIX}/lib/libfribidi.a" \
    -Wl,--end-group \
    -static-libstdc++ -static-libgcc -lm -lpthread \
    -o "${OUT_SO}"

${STRIP} --strip-unneeded "${OUT_SO}"

echo "==> Pronto! Verificando ABI, símbolos exportados e dependências:"
readelf -h "${OUT_SO}" | grep -E "Machine|Flags" || true
nm -D --defined-only "${OUT_SO}" | grep nuvio_ass_ || true
readelf -d "${OUT_SO}" | grep NEEDED || true
readelf -V "${OUT_SO}" | grep -oE "GLIBC_[0-9.]+" | sort -Vu | tail -n 5 || true
ls -lh "${OUT_SO}"
