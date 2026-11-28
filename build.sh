#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
export VINTAGEPORT_WORK_DIR=${VINTAGEPORT_WORK_DIR:-"$ROOT_DIR/trabalho"}
GLFW_DIR="$ROOT_DIR/app/src/main/cpp/glfw34"

if [[ ! -f "$GLFW_DIR/src/android_window.c" ]]; then
  echo "Error: the GLFW submodule is missing. Run 'git submodule update --init --recursive' first." >&2
  exit 1
fi
cp "$ROOT_DIR/app/src/main/cpp/glfw34.android_window.c" "$GLFW_DIR/src/android_window.c"

if [[ -z ${JAVA_HOME:-} ]]; then
  if [[ -d "$VINTAGEPORT_WORK_DIR/tools/jdk-21.0.13.1+2" ]]; then
    export JAVA_HOME="$VINTAGEPORT_WORK_DIR/tools/jdk-21.0.13.1+2"
  else
    echo "Error: JDK 21 is required (set JAVA_HOME)." >&2
    exit 1
  fi
fi
if [[ -z ${ANDROID_HOME:-} && -d "$VINTAGEPORT_WORK_DIR/tools/android-sdk" ]]; then
  export ANDROID_HOME="$VINTAGEPORT_WORK_DIR/tools/android-sdk"
fi
if [[ -z ${ANDROID_HOME:-} ]]; then
  echo "Error: the Android SDK is required (set ANDROID_HOME)." >&2
  exit 1
fi
export ANDROID_SDK_ROOT="$ANDROID_HOME"
export GRADLE_USER_HOME=${GRADLE_USER_HOME:-"$VINTAGEPORT_WORK_DIR/gradle-home"}

bash "$ROOT_DIR/gradlew" assembleDebug --no-daemon
