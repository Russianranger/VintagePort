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
dotnet "$sdk/Roslyn/bincore/csc.dll" -nologo -nostdlib -optimize+ -out:"$work/Probe.dll" "${refs[@]}" "$here/Program.cs"
printf '%s\n' '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' > "$work/Probe.runtimeconfig.json"
"$runtime" "$work/Probe.dll"
