#!/usr/bin/env bash
# Builds the mod and installs it into the game, in one step:
#
#     ./install.sh [Configuration]      # Release by default; passed on to build.sh
#
# Every copy of this mod already in the game's Mods folder is removed first, whatever its version and
# whatever it is called: a zip or folder whose modinfo.json gives this mod's id. An entry with no readable
# modinfo.json is taken for this mod when its name starts with the mod id. The game loads one mod per id,
# so a copy left beside the new one could be the one it picks.
#
# The game reads its mods at start, so a running game keeps the build it has until it is restarted.
#
# Set VINTAGE_STORY_DATA if the game's data folder is not ~/.config/VintagestoryData, and VINTAGE_STORY
# (see build.sh) if the game is not installed in one of the usual places.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
project="$root/src/VSTerrainDiffusion"
mods="${VINTAGE_STORY_DATA:-$HOME/.config/VintagestoryData}/Mods"

# The mod's id and the zip build.sh packs, both from modinfo.json.
read -r modid version < <(python3 -c '
import json, sys
info = json.load(open(sys.argv[1], encoding="utf-8-sig"))
print(info["modid"], info["version"])' "$project/modinfo.json")
archive="$root/dist/${modid}_$version.zip"

"$root/build.sh" "$@"
[[ -f "$archive" ]] || { echo "build.sh did not produce $archive" >&2; exit 1; }

# Lists the installed copies of the mod in the Mods folder, NUL-separated.
find_installed='
import json, os, sys, zipfile

mods, modid = sys.argv[1], sys.argv[2].lower()

def installed_id(path):
    """The mod id in the entry'"'"'s modinfo.json (lower case), "" for one without an id, None if unreadable."""
    try:
        if os.path.isdir(path):
            with open(os.path.join(path, "modinfo.json"), encoding="utf-8-sig") as f:
                text = f.read()
        elif zipfile.is_zipfile(path):
            with zipfile.ZipFile(path) as z:
                name = next((n for n in z.namelist() if n.lower() == "modinfo.json"), None)
                if name is None:
                    return None
                text = z.read(name).decode("utf-8-sig")
        else:
            return None
        info = json.loads(text)
    except (OSError, ValueError, zipfile.BadZipFile):
        return None
    # The game reads modinfo.json case-insensitively, so "modID" is as good as "modid".
    ids = [value for key, value in info.items() if key.lower() == "modid" and isinstance(value, str)]
    return ids[0].lower() if ids else ""

for entry in sorted(os.listdir(mods)):
    path = os.path.join(mods, entry)
    found = installed_id(path)
    if found == modid or (found is None and entry.lower().startswith(modid)):
        sys.stdout.write(path + "\0")
'

mkdir -p "$mods"
while IFS= read -r -d '' old; do
    echo "Removing $old"
    rm -rf -- "$old"
done < <(python3 -c "$find_installed" "$mods" "$modid")

cp "$archive" "$mods/"
echo "Installed $(basename "$archive") into $mods"
if pgrep -x Vintagestory > /dev/null; then
    echo "The game is running: restart it to load this build."
fi
