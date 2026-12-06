#!/usr/bin/env bash
# Linux, .NET 8+ SDK and .NET 10 runtime. Use the packaged bootstrap by default.
# Optional second argument: another touchcontroller.tgz, or a generated VintagePort.VintagestoryAPI.dll.
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
client=$(realpath -- "${1:?Pass the extracted Vintage Story 1.22.7 Linux client directory}")
input=$(realpath -- "${2:-$here/../../app/src/main/assets/touchcontroller.tgz}")
runtime=${DOTNET_RUNTIME:-dotnet}
stock=034283e7e9d98eae45ee63005576fd89badc3c995b531cc4c3fe46f3eb2d3296
patched=bbe1f915e43368472fbee0a65cd5fc91aff74f0b0f0fffb949172000e7a001d1
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cd "$work"
cp "$client"/{VintagestoryAPI,VintagestoryLib,Eto}.dll .
echo "$stock  VintagestoryAPI.dll" | sha256sum --check --quiet

# Use the installed runtime references to compile against the game's .NET 10 API
# without downloading new SDK targeting packs or resolving NuGet dependencies.
sdk=$(dotnet --list-sdks | tail -1 | sed -E 's/^([^ ]+) \[(.*)\]$/\2\/\1/')
rt=$("$runtime" --list-runtimes | sed -nE 's/^Microsoft.NETCore.App (10\.[^ ]+) \[(.*)\]$/\2\/\1/p' | tail -1)
test -n "$rt" || { echo "A .NET 10 runtime is required" >&2; exit 1; }
refs=()
for file in "$rt"/*.dll VintagestoryAPI.dll; do refs+=("-r:$file"); done
dotnet "$sdk/Roslyn/bincore/csc.dll" -nologo -nostdlib -optimize+ -out:Vintagestory.dll "${refs[@]}" "$here/Program.cs"

# Separate processes ensure that an earlier assembly binding cannot mask a bad preload.
export DOTNET_TieredCompilation=0
if [[ "$input" == *.dll ]]; then
    cp "$client"/Lib/*.dll .
    printf '%s\n' '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' > Vintagestory.runtimeconfig.json
    "$runtime" Vintagestory.dll "$stock"
    mv trace.bin stock.bin
    cp "$input" VintagestoryAPI.dll
    "$runtime" Vintagestory.dll "$patched"
else
    mkdir Lib
    cp "$client"/Lib/*.dll Lib/
    tar -xzf "$input"
    VINTAGEPORT_STOCK_MESH=1 "$runtime" TouchController.dll "$stock"
    mv trace.bin stock.bin
    # Generate, reuse, opt out with a warm cache, then repair interrupted output.
    for mode in generate cached disabled repair; do
        if [[ "$mode" == disabled ]]; then
            VINTAGEPORT_STOCK_MESH=1 "$runtime" TouchController.dll "$stock"
        else
            if [[ "$mode" == repair ]]; then printf incomplete > VintagePort.VintagestoryAPI.dll; fi
            VINTAGEPORT_STOCK_MESH=0 "$runtime" TouchController.dll "$patched"
        fi
        cmp stock.bin trace.bin
        echo "$stock  VintagestoryAPI.dll" | sha256sum --check --quiet
    done
fi
cmp stock.bin trace.bin
echo "PASS  Stock and optimized mesh accounting traces match byte for byte."
