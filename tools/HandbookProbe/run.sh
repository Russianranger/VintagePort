#!/usr/bin/env bash
# .NET SDK with a .NET 10 runtime. Compare both startup modes in a disposable client.
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
client=$(realpath -- "${1:?Pass the extracted Vintage Story 1.22.7 Linux client directory}")
bundle=$(realpath -- "${2:-$here/../../app/src/main/assets/touchcontroller.tgz}")
runtime=${DOTNET_RUNTIME:-dotnet}
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cd "$work"
cp "$client"/{VintagestoryAPI,VintagestoryLib,Eto}.dll .
mkdir Lib
cp "$client"/Lib/*.dll Lib/
tar -xzf "$bundle"
cp "$client"/Mods/{VSEssentials,VSSurvivalMod}.dll Mods/

sdk=$(dotnet --list-sdks | tail -1 | sed -E 's/^([^ ]+) \[(.*)\]$/\2\/\1/')
rt=$("$runtime" --list-runtimes | sed -nE 's/^Microsoft.NETCore.App (10\.[^ ]+) \[(.*)\]$/\2\/\1/p' | tail -1)
test -n "$rt" || { echo "A .NET 10 runtime is required" >&2; exit 1; }
refs=()
for file in "$rt"/*.dll VintagestoryAPI.dll Mods/VSSurvivalMod.dll Mods/VSEssentials.dll VintagePort.Mesh.dll; do refs+=("-r:$file"); done
dotnet "$sdk/Roslyn/bincore/csc.dll" -nologo -nostdlib -optimize+ -out:Vintagestory.dll "${refs[@]}" "$here/Program.cs" "$here/Transitions.cs" "$here/Filtering.cs"

export DOTNET_TieredCompilation=0
VINTAGEPORT_STOCK_MESH=1 "$runtime" VintagePort.Mesh.dll stock
VINTAGEPORT_STOCK_MESH=0 "$runtime" VintagePort.Mesh.dll optimized
