#!/usr/bin/env bash
# Usage: tools/RenderWorkProbe/run.sh /path/to/vintagestory [touchcontroller.tgz]
# Build with a .NET SDK and launch with the client's .NET 10 runtime.
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
game=$(realpath -- "${1:?Pass the extracted Vintage Story 1.22.7 client directory}")
bundle=$(realpath -- "${2:-$here/../../app/src/main/assets/touchcontroller.tgz}")
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
dotnet new console --name RenderWorkProbe --no-restore --output "$work" >/dev/null
cp "$here/Program.cs" "$work/"
cat > "$work/Directory.Build.props" <<'EOF_PROPS'
<Project>
  <ItemGroup>
    <Reference Include="Mono.Cecil" HintPath="$(GameLib)/Mono.Cecil.dll" />
  </ItemGroup>
</Project>
EOF_PROPS
dotnet build "$work" -p:GameLib="$game/Lib" -p:NuGetAudit=false --output "$work/out" --verbosity quiet
tar -xOzf "$bundle" TouchController.VintagestoryLib.dll > "$work/renderer.dll"
tar -xzf "$bundle" -C "$work" VintagePort.Mesh.dll
for stock in 0 1; do
    DOTNET_ROLL_FORWARD=Major VINTAGEPORT_STOCK_RENDER="$stock" "${DOTNET_RUNTIME:-dotnet}" \
        "$work/out/RenderWorkProbe.dll" "$game" "$work/renderer.dll"
done
