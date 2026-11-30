"""Print the meta.json that goes inside the release zip (Jellyfin reads it when installing from a zip)."""
import datetime
import json
import sys

from common import notes, plugin, target_abi

version = sys.argv[1]
p = plugin()
print(json.dumps({
    "category": p["category"],
    "changelog": notes(version),
    "description": p["description"],
    "guid": p["guid"],
    "name": p["name"],
    "overview": p["overview"],
    "owner": p["owner"],
    "targetAbi": target_abi(),
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    "version": version,
    "status": "Active",
    "autoUpdate": True,
    "imagePath": "",
    "assemblies": ["Jellyfin.Plugin.QualityDownload.dll"],
}, indent=2))
