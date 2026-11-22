#!/bin/sh
set -eu
directory=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
export LD_LIBRARY_PATH="$directory/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
if [ -d /usr/lib/jellyfin-ffmpeg/lib ]; then
    export LD_LIBRARY_PATH="$LD_LIBRARY_PATH:/usr/lib/jellyfin-ffmpeg/lib"
fi
# Discover Jellyfin's Intel/AMD ICDs without overriding an explicit operator selection.
if [ -z "${VK_DRIVER_FILES:-}${VK_ICD_FILENAMES:-}" ] && [ -d /usr/lib/jellyfin-ffmpeg/share/vulkan/icd.d ]; then
    export XDG_DATA_DIRS="/usr/lib/jellyfin-ffmpeg/share:${XDG_DATA_DIRS:-/usr/local/share:/usr/share}"
    echo 'DVD encoding: Slang Vulkan discovery includes Jellyfin ICDs; no CPU Vulkan driver is bundled.' >&2
else
    echo "DVD encoding: Slang Vulkan uses explicit/system discovery; VK_DRIVER_FILES=${VK_DRIVER_FILES:-unset}; VK_ICD_FILENAMES=${VK_ICD_FILENAMES:-unset}." >&2
fi
exec "$directory/slangfx.bin" "$@"
