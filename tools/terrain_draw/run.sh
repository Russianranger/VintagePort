#!/bin/sh
# Run on Linux from a checkout with the GLFW submodule initialized.
set -eu
cd "$(dirname "$0")"
src=../../app/src/main/cpp
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
set -- -std=c99 -D_POSIX_C_SOURCE=200809L -Wall -Wextra -Werror -I"$src" -I"$src/glfw34/src"
cc "$@" -fPIC -shared mock_egl.c -o "$work/libEGL_angle.so"
cc "$@" -rdynamic test.c "$src/terrain_draw.c" -ldl -o "$work/test"
LD_LIBRARY_PATH="$work" "$work/test"
