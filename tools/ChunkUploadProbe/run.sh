#!/usr/bin/env bash
# Pass an extracted 1.22.7 Linux client directory, plus an optional rebuilt touch bundle.
# The SDK builds a disposable test executable. Execution requires a .NET 10 runtime.
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
game=$(realpath -- "${1:?Pass the extracted Vintage Story 1.22.7 client directory}")
bundle=$(realpath -- "${2:-$here/../../app/src/main/assets/touchcontroller.tgz}")
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
dotnet new console --name ChunkUploadProbe --no-restore --output "$work" >/dev/null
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
for stock in 0 1; do
    DOTNET_ROLL_FORWARD=Major VINTAGEPORT_STOCK_UPLOADS="$stock" "${DOTNET_RUNTIME:-dotnet}" \
        "$work/out/ChunkUploadProbe.dll" "$game" "$work/renderer.dll"
done
