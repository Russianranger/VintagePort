#!/usr/bin/env bash
# Start the real 1.22.7 client in a disposable Linux directory, without PDBs, graphics or an account.
set -euo pipefail
here=$(cd -- "$(dirname -- "$0")" && pwd)
game=$(realpath -- "${1:?Pass the extracted Vintage Story 1.22.7 client directory}")
bundle=$(realpath -- "${2:-$here/../../app/src/main/assets/touchcontroller.tgz}")
runtime=${DOTNET_RUNTIME:-dotnet}
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
ulimit -c 0
dotnet new console --name ClientLaunchProbe --no-restore --output "$work/probe" >/dev/null
cp "$here/Program.cs" "$work/probe/"
cat > "$work/probe/Directory.Build.props" <<'EOF_PROPS'
<Project>
  <ItemGroup>
    <Reference Include="Mono.Cecil" HintPath="$(GameLib)/Mono.Cecil.dll" />
  </ItemGroup>
</Project>
EOF_PROPS
dotnet build "$work/probe" -p:GameLib="$game/Lib" -p:NuGetAudit=false --output "$work/out" --verbosity quiet

mkdir -p "$work/game/Lib" "$work/home" "$work/tmp"
cd "$work/game"
cp "$game"/{Vintagestory,VintagestoryAPI,VintagestoryLib,Eto}.dll .
cp "$game"/Lib/*.dll Lib/
tar -xzf "$bundle"
export HOME="$work/home" XDG_CONFIG_HOME="$work/home/.config" TMPDIR="$work/tmp"
unset DISPLAY WAYLAND_DISPLAY
export VINTAGEPORT_STOCK_MESH=0
sha256sum Vintagestory.dll VintagestoryAPI.dll VintagestoryLib.dll VintagePort.Mesh.dll TouchController.dll > before.sha256
DOTNET_ROLL_FORWARD=Major "$runtime" "$work/out/ClientLaunchProbe.dll"
for mode in generated cached; do
    "$runtime" VintagePort.Mesh.dll --dataPath "$work/$mode" 2>&1 | tee launch.log
    grep -Fq "VintagePort mesh accounting active $mode" launch.log
    grep -Fq 'Game Version: v1.22.7' "$work/$mode/Logs/client-main.log"
    grep -Fxq "$(cat expected-trace.txt)" launch.log
    sha256sum --check --quiet before.sha256
    echo "PASS  Real 1.22.7 ClientLogger and CleanStackTrace without symbols ($mode API)."
done
