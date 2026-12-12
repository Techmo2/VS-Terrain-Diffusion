#!/usr/bin/env bash
# Builds the mod (build.sh) and installs the zip it produced into the game's Mods folder, replacing any
# vsterraindiffusion files already there. Arguments are passed on to build.sh (e.g. the configuration).
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
mods="/home/bradly/.config/VintagestoryData/Mods"

"$root/build.sh" "$@"

# The same name build.sh packs to
version="$(python3 -c "import json;print(json.load(open('$root/src/VSTerrainDiffusion/modinfo.json'))['version'])")"
archive="$root/dist/vsterraindiffusion_$version.zip"
[[ -f "$archive" ]] || { echo "Missing $archive" >&2; exit 1; }

mkdir -p "$mods"
find "$mods" -maxdepth 1 -name '*vsterraindiffusion*' -print -delete
cp "$archive" "$mods/"
echo "Installed $(basename "$archive") into $mods"
