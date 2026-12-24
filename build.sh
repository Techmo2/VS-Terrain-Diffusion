#!/usr/bin/env bash
# Builds the mod and its Watersheds companion and packs them into
#     dist/vsterraindiffusion_<version>.zip
#     dist/vstdwatershedscompat_<version>.zip
#
# Set VINTAGE_STORY to your Vintage Story install if it is not at /opt/vintagestory.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
configuration="${1:-Release}"
dist="$root/dist"

# Packs one built mod: its modinfo.json and icon, and the given files and folders.
#     pack <project dir> <file or folder>...
pack() {
    local project="$1"; shift
    local modid version archive staging
    read -r modid version < <(python3 -c '
import json, sys
info = json.load(open(sys.argv[1], encoding="utf-8-sig"))
print(info["modid"], info["version"])' "$project/modinfo.json")
    archive="$dist/${modid}_$version.zip"

    echo "Packing $archive"
    mkdir -p "$dist"
    rm -f "$archive"
    staging="$(mktemp -d)"
    cp "$project/modinfo.json" "$staging/"
    [ -f "$project/modicon.png" ] && cp "$project/modicon.png" "$staging/"
    cp -r "$@" "$staging/"
    (cd "$staging" && zip -qr "$archive" .)
    rm -rf "$staging"

    echo "Done: $archive"
    unzip -l "$archive"
}

echo "Building $configuration..."
dotnet build "$root/src/VSTerrainDiffusion" -c "$configuration" -v minimal -nologo
dotnet build "$root/src/VSTDWatershedsCompat" -c "$configuration" -v minimal -nologo

terrain="$root/src/VSTerrainDiffusion"
pack "$terrain" "$terrain/bin/$configuration/VSTerrainDiffusion.dll" "$terrain/bin/$configuration/TerrainDiffusion.Water.dll" \
    "$terrain/worldconfig.json" "$terrain/assets"

watersheds="$root/src/VSTDWatershedsCompat"
pack "$watersheds" "$watersheds/bin/$configuration/VSTDWatershedsCompat.dll"
