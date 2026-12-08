#!/bin/sh
# Builds the three mod assemblies with the C# compiler of the .NET SDK and (with "deploy") copies them
# into the game's BepInEx folders. No NuGet packages are needed: everything is referenced from the game.
set -e
cd "$(dirname "$0")"
# The game folder: by default two levels up (the repository sits in <game>/BigMapMod); BIGMAP_GAME overrides it.
if [ -n "$BIGMAP_GAME" ]; then GAME="$BIGMAP_GAME"; else GAME="$(cd ../.. && pwd -W 2>/dev/null || (cd ../.. && pwd))"; fi
M="$GAME/Stronghold 1 Definitive Edition_Data/Managed"
B="$GAME/BepInEx/core"
SDKLINE="$(dotnet --list-sdks | tail -1)"
SDKVER="${SDKLINE%% *}"
SDKDIR="$(echo "$SDKLINE" | sed 's/^[^[]*\[\(.*\)\]$/\1/')"
CSC="$SDKDIR/$SDKVER/Roslyn/bincore/csc.dll"
mkdir -p out obj

common() {
    cat <<EOF
-nologo
-nostdlib+
-langversion:7.3
-optimize+
-deterministic+
-debug-
-target:library
-nowarn:1701,1702
-r:"$M/mscorlib.dll"
-r:"$M/System.dll"
-r:"$M/System.Core.dll"
EOF
}

{ common; cat <<EOF
-r:"$M/UnityEngine.CoreModule.dll"
-out:out/BigMapMod.Bridge.dll
src/Bridge.cs
src/Limits.cs
src/Shapes.cs
EOF
} > obj/bridge.rsp
dotnet "$CSC" -noconfig @obj/bridge.rsp

{ common; cat <<EOF
-r:"$B/Mono.Cecil.dll"
-r:"$B/Mono.Cecil.Rocks.dll"
-r:"$B/BepInEx.dll"
-out:out/BigMapMod.Patcher.dll
src/Patcher.cs
src/PatcherEntry.cs
src/EnginePatcher.cs
src/Limits.cs
src/Shapes.cs
src/ShapeScan.cs
EOF
} > obj/patcher.rsp
dotnet "$CSC" -noconfig @obj/patcher.rsp

{ common; cat <<EOF
-unsafe+
-r:"$M/UnityEngine.CoreModule.dll"
-r:"$M/UnityEngine.dll"
-r:"$M/UnityEngine.TilemapModule.dll"
-r:"$M/UnityEngine.GridModule.dll"
-r:"$M/UnityEngine.IMGUIModule.dll"
-r:"$M/UnityEngine.TextRenderingModule.dll"
-r:"$M/UnityEngine.InputLegacyModule.dll"
-r:"$M/Unity.RenderPipelines.Universal.Runtime.dll"
-r:"$M/Unity.RenderPipelines.Core.Runtime.dll"
-r:"$M/Noesis.NoesisGUI.dll"
-r:"$M/Assembly-CSharp.dll"
-r:"$B/BepInEx.dll"
-r:"$B/0Harmony.dll"
-r:out/BigMapMod.Bridge.dll
-out:out/BigMapMod.dll
src/Plugin.cs
src/EnginePatcher.cs
src/RowHook.cs
src/PaintHook.cs
src/PictureHook.cs
src/PictureSkip.cs
src/PicturePolicy.cs
src/TileScan.cs
src/TileView.cs
src/Radar.cs
src/PerfLog.cs
src/PoolGrow.cs
src/LimitHook.cs
src/FarFreeze.cs
src/RowGroups.cs
src/MapExport.cs
src/MapExportHold.cs
src/MapExportUi.cs
src/MapImageCapture.cs
src/MapImagePlan.cs
src/PngStream.cs
EOF
} > obj/plugin.rsp
dotnet "$CSC" -noconfig @obj/plugin.rsp

ls -la out/*.dll | awk '{print $5, $9}'
if [ "$1" = "deploy" ]; then
    mkdir -p "$GAME/BepInEx/plugins/BigMapMod" "$GAME/BepInEx/patchers"
    cp out/BigMapMod.dll out/BigMapMod.Bridge.dll ../patch/patch_table.bin "$GAME/BepInEx/plugins/BigMapMod/"
    cp out/BigMapMod.Patcher.dll "$GAME/BepInEx/patchers/"
    echo "deployed to $GAME/BepInEx"
fi
