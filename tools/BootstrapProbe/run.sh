#!/usr/bin/env bash
# Linux, .NET 10 SDK. Pass an extracted, unmodified Vintage Story 1.22.7 Linux client directory.
# This substitutes only the game entry point in a disposable directory. No account or display required.
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
client=$(realpath -- "${1:?Pass the extracted Vintage Story 1.22.7 client directory}")
bundle=$(realpath -- "${2:-$here/../../app/src/main/assets/touchcontroller.tgz}")
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

dotnet new console --no-restore --name Vintagestory --output "$work/probe" >/dev/null
cp "$here/Program.cs" "$work/probe/Program.cs"
# Inspect the actual loaded renderer using the client's existing managed assembly reader.
cat > "$work/probe/Directory.Build.props" <<'EOF'
<Project>
  <ItemGroup>
    <Reference Include="Mono.Cecil" HintPath="$(GameLib)/Mono.Cecil.dll" Private="false" />
  </ItemGroup>
</Project>
EOF
dotnet build "$work/probe" -p:GameLib="$client/Lib" -p:NuGetAudit=false --output "$work/play" --verbosity quiet
cd "$work/play"
cp "$client"/{VintagestoryLib,VintagestoryAPI,Eto}.dll .
mkdir -p Lib
cp "$client"/Lib/*.dll Lib/
tar -xzf "$bundle"
cmp TouchController.dll Mods/TouchController.dll
cmp TouchController.deps.json VintagePort.Mesh.deps.json
cmp TouchController.runtimeconfig.json VintagePort.Mesh.runtimeconfig.json
sha256sum VintagestoryLib.dll VintagestoryAPI.dll TouchController.VintagestoryLib.dll TouchController.dll Mods/TouchController.dll VintagePort.Mesh.* TouchController.*json > before.sha256

for mode in original two-sided; do
    for stock in 0 1; do
        VINTAGEPORT_STOCK_MESH="$stock" VINTAGEPORT_STOCK_RENDER="$stock" VINTAGEPORT_BLOCK_FACES="$mode" "${DOTNET_RUNTIME:-dotnet}" VintagePort.Mesh.dll
        sha256sum --check --quiet before.sha256
    done
done

# The launcher should get a failure status and the chain of exception types, even
# when the normal game logger cannot start. Never print arbitrary exception text.
status=0
VINTAGEPORT_STOCK_MESH=0 "${DOTNET_RUNTIME:-dotnet}" VintagePort.Mesh.dll --probe-startup-failure > failure.log 2>&1 || status=$?
test "$status" = 1
grep -Fq 'VintagePort startup failed stage=client error=InvalidOperationException' failure.log
if grep -Fq 'must-not-appear-in-diagnostics' failure.log; then exit 1; fi
echo 'PASS  Managed startup failure reached the launcher without exception text.'
