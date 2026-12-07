#!/usr/bin/env bash
# Linux, .NET 8+ SDK and .NET 10 runtime. Use the packaged bootstrap by default.
# Optional second argument: another touchcontroller.tgz, or a generated VintagePort.VintagestoryAPI.dll.
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
client=$(realpath -- "${1:?Pass the extracted Vintage Story 1.22.7 Linux client directory}")
input=$(realpath -- "${2:-$here/../../app/src/main/assets/touchcontroller.tgz}")
runtime=${DOTNET_RUNTIME:-dotnet}
stock=034283e7e9d98eae45ee63005576fd89badc3c995b531cc4c3fe46f3eb2d3296
patched=329781725749f8bb9ea9e4aba1def651ee991775df9d38ac2350d95a9bfb6e5c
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
dotnet "$sdk/Roslyn/bincore/csc.dll" -nologo -nostdlib -optimize+ -out:Vintagestory.dll "${refs[@]}" "$here/Program.cs" "$here/TerrainClones.cs"

# Separate processes ensure that an earlier assembly binding cannot mask a bad preload.
export DOTNET_TieredCompilation=0
if [[ "$input" == *.dll ]]; then
    cp "$client"/Lib/*.dll .
    printf '%s\n' '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' > Vintagestory.runtimeconfig.json
    "$runtime" Vintagestory.dll "$stock" stock
    mv trace.bin stock.bin
    cp "$input" VintagestoryAPI.dll
    "$runtime" Vintagestory.dll "$patched" optimized
else
    mkdir Lib
    cp "$client"/Lib/*.dll Lib/
    tar -xzf "$input"
    cmp TouchController.deps.json VintagePort.Mesh.deps.json
    cmp TouchController.runtimeconfig.json VintagePort.Mesh.runtimeconfig.json
    dotnet "$sdk/Roslyn/bincore/csc.dll" -nologo -nostdlib -target:library -out:ProbeHook.dll "${refs[@]}" "$here/ProbeHook.cs"

    launch() {
        local disabled=$1 expected=$2 status=$3 mode=stock
        if [[ "$expected" == "$patched" ]]; then mode=optimized; fi
        VINTAGEPORT_STOCK_MESH=$disabled "$runtime" VintagePort.Mesh.dll "$expected" "$mode" "${4:-normal}" | tee launch.log
        grep -Fq "VintagePort mesh accounting $status" launch.log
        echo "$source  VintagestoryAPI.dll" | sha256sum --check --quiet
        if [[ -f stock.bin ]]; then cmp stock.bin trace.bin; fi
    }

    source=$stock
    cache=VintagePort.VintagestoryAPI.dll
    launch 1 "$stock" disabled
    mv trace.bin stock.bin
    test ! -e "$cache"
    launch 0 "$patched" "active generated"
    DOTNET_STARTUP_HOOKS="$work/ProbeHook.dll" launch 0 "$patched" "active cached" order
    launch 1 "$stock" disabled
    printf incomplete > "$cache"
    launch 0 "$patched" "active generated"

    # The default load context cannot replace an API that another host already bound.
    DOTNET_STARTUP_HOOKS="$work/ProbeHook.dll" PROBE_PRELOAD_STOCK=1 launch 0 "$stock" preloaded order
    mv "$cache" warm-cache.dll
    mkdir "$cache"
    launch 0 "$stock" unavailable
    rmdir "$cache"
    mv Lib/Mono.Cecil.dll withheld-cecil.dll
    launch 0 "$stock" unavailable
    mv withheld-cecil.dll Lib/Mono.Cecil.dll
    mv warm-cache.dll "$cache"

    # The added PE overlay keeps the disposable client functional while changing
    # its digest. A cached optimization must never override an unrecognized import.
    printf unrecognized >> VintagestoryAPI.dll
    source=$(sha256sum VintagestoryAPI.dll | cut -d' ' -f1)
    launch 0 "$source" "unrecognized API"
    echo "$patched  $cache" | sha256sum --check --quiet
fi
cmp stock.bin trace.bin
echo "PASS  Stock and optimized mesh accounting traces match byte for byte."
