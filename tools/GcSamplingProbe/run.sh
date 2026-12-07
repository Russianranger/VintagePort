#!/usr/bin/env bash
# Host-only test. Exercise the timer in the packaged assembly without loading the game.
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
bundle=$(realpath -- "${1:?Pass the rebuilt touchcontroller.tgz}")
runtime=${DOTNET_RUNTIME:-dotnet}
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

# Use the installed SDK compiler and .NET 10 runtime references, with no NuGet restore.
sdk=$(dotnet --list-sdks | tail -1 | sed -E 's/^([^ ]+) \[(.*)\]$/\2\/\1/')
rt=$("$runtime" --list-runtimes | sed -nE 's/^Microsoft.NETCore.App (10\.[^ ]+) \[(.*)\]$/\2\/\1/p' | tail -1)
test -n "$rt" || { echo "A .NET 10 runtime is required" >&2; exit 1; }
refs=()
for file in "$rt"/*.dll; do refs+=("-r:$file"); done
tar -xOzf "$bundle" VintagePort.Mesh.dll > "$work/VintagePort.Mesh.dll"
tar -xOzf "$here/../../app/src/main/assets/dotnet-runtime.tgz" \
    ./shared/Microsoft.NETCore.App/10.0.0/System.Private.CoreLib.dll > "$work/android-corelib.dll"
dotnet "$sdk/Roslyn/bincore/csc.dll" -nologo -nostdlib -optimize+ -out:"$work/Probe.dll" "${refs[@]}" "$here/Program.cs"
printf '%s\n' '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' > "$work/Probe.runtimeconfig.json"
# Run identical workloads with the optional comparison switched off and on.
VINTAGEPORT_SAMPLE_HEAP=1 "$runtime" "$work/Probe.dll" "$work/android-corelib.dll" &
comparison=$!
env -u VINTAGEPORT_SAMPLE_HEAP "$runtime" "$work/Probe.dll" "$work/android-corelib.dll"
wait "$comparison"

# Exercise the native callback through a fake runtime in a private directory.
lib="$work/shared/Microsoft.NETCore.App/10.0.0"
mkdir -p "$lib"
cc -std=c11 -Wall -Wextra -Werror -shared -fPIC "$here/FakeMono.c" -o "$lib/libcoreclr.so"
cc -std=c11 -Wall -Wextra -Werror "$here/NativeProbe.c" -ldl -o "$work/gc-probe"
for mode in missing loaded success; do "$work/gc-probe" "$mode" "$work"; done
cc -std=c11 -shared -fPIC -Dmono_profiler_set_gc_event_callback=unsupported "$here/FakeMono.c" -o "$lib/libcoreclr.so"
"$work/gc-probe" unsupported "$work"
