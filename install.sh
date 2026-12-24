#!/usr/bin/env bash
# Builds the mod and installs it into the game, in one step:
#
#     ./install.sh [Configuration]      # Release by default; passed on to build.sh
#
# Its Watersheds companion (VSTDWatershedsCompat) is installed with it when Algernon's Watersheds is in the
# Mods folder, and removed when it is not (it cannot load without Watersheds).
#
# Every copy of a mod already in the game's Mods folder is removed first, whatever its version and
# whatever it is called: a zip or folder whose modinfo.json gives the mod's id. An entry with no readable
# modinfo.json is taken for the mod when its name starts with the mod id. The game loads one mod per id,
# so a copy left beside the new one could be the one it picks.
#
# The game reads its mods at start, so a running game keeps the build it has until it is restarted.
#
# Set VINTAGE_STORY_DATA if the game's data folder is not ~/.config/VintagestoryData, and VINTAGE_STORY
# (see build.sh) if the game is not installed in one of the usual places.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
mods="${VINTAGE_STORY_DATA:-$HOME/.config/VintagestoryData}/Mods"

"$root/build.sh" "$@"

# Lists the installed copies of a mod in the Mods folder, NUL-separated: find_installed <mods> <modid>.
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

# A mod's id and version, from its project's modinfo.json.
mod_info() {
    python3 -c '
import json, sys
info = json.load(open(sys.argv[1], encoding="utf-8-sig"))
print(info["modid"], info["version"])' "$1/modinfo.json"
}

# Removes every installed copy of a mod.
remove_installed() {
    local old
    while IFS= read -r -d '' old; do
        echo "Removing $old"
        rm -rf -- "$old"
    done < <(python3 -c "$find_installed" "$mods" "$1")
}

# Replaces the installed copies of the mod built from a project with the zip build.sh packed.
install_mod() {
    local modid version archive
    read -r modid version < <(mod_info "$1")
    archive="$root/dist/${modid}_$version.zip"
    [[ -f "$archive" ]] || { echo "build.sh did not produce $archive" >&2; exit 1; }
    remove_installed "$modid"
    cp "$archive" "$mods/"
    echo "Installed $(basename "$archive") into $mods"
}

mkdir -p "$mods"
install_mod "$root/src/VSTerrainDiffusion"

companion="$root/src/VSTDWatershedsCompat"
if [[ -n "$(python3 -c "$find_installed" "$mods" watersheds)" ]]; then
    install_mod "$companion"
else
    read -r companion_id _ < <(mod_info "$companion")
    remove_installed "$companion_id"
    echo "Algernon's Watersheds is not installed, so its companion $companion_id is not either."
fi

if pgrep -x Vintagestory > /dev/null; then
    echo "The game is running: restart it to load this build."
fi
