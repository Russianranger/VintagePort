#!/usr/bin/env bash
# Rebuild the Android prebuilt from the same 1.5.7 source and public ABI, with
# 16 KB LOAD segment alignment for arm64 devices. See app/src/main/assets/licenses/Zstandard.txt.
# Expected Linux x86_64 build SHA-256: 109bb2d779d796e93a5e64bde9a30d6c007811164c592b7b18bd239a804427ff.
set -euo pipefail
: "${ANDROID_HOME:?Set ANDROID_HOME to the SDK used to build VintagePort}"
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
ndk="$ANDROID_HOME/ndk/27.0.12077973"
cmake_dir="$ANDROID_HOME/cmake/3.22.1/bin"
source_commit=f8745da6ff1ad1e7bab384bd1f9d742439278e99
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
git init -q "$work/src"
git -C "$work/src" fetch -q --depth 1 https://github.com/facebook/zstd.git "$source_commit"
git -C "$work/src" checkout -q --detach FETCH_HEAD
"$cmake_dir/cmake" -S "$work/src/build/cmake" -B "$work/build" -G Ninja \
    -DCMAKE_MAKE_PROGRAM="$cmake_dir/ninja" \
    -DCMAKE_TOOLCHAIN_FILE="$ndk/build/cmake/android.toolchain.cmake" \
    -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=21 -DANDROID_SUPPORT_FLEXIBLE_PAGE_SIZES=ON \
    -DCMAKE_BUILD_TYPE=Release -DCMAKE_C_FLAGS_RELEASE="-O3 -DNDEBUG -g0" \
    -DCMAKE_ASM_FLAGS_RELEASE="-O3 -DNDEBUG -g0" -DZSTD_BUILD_STATIC=OFF -DZSTD_BUILD_PROGRAMS=OFF \
    -DZSTD_BUILD_TESTS=OFF -DZSTD_MULTITHREAD_SUPPORT=ON -DCMAKE_C_VISIBILITY_PRESET=default \
    -DCMAKE_PLATFORM_NO_VERSIONED_SONAME=ON
"$cmake_dir/cmake" --build "$work/build" --parallel --target libzstd_shared
strip_tool=("$ndk"/toolchains/llvm/prebuilt/*/bin/llvm-strip)
"${strip_tool[0]}" --strip-unneeded -o "$work/libzstd.so" "$work/build/lib/libzstd.so"
install -m 0644 "$work/libzstd.so" "$root/app/src/main/jniLibs/arm64-v8a/libzstd.so"
