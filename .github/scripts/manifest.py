"""Add a released version to manifest.json (newest first): manifest.py VERSION SOURCE_URL MD5 NOTES_FILE."""
import datetime
import json
import os
import sys

from common import ROOT, target_abi

version, url, md5, notes_file = sys.argv[1:5]
path = os.path.join(ROOT, "manifest.json")
with open(path, encoding="utf-8") as f:
    manifest = json.load(f)
with open(notes_file, encoding="utf-8") as f:
    changelog = f.read().strip()
entry = {
    "version": version,
    "changelog": changelog,
    "targetAbi": target_abi(),
    "sourceUrl": url,
    "checksum": md5,
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
}
versions = [v for v in manifest[0].get("versions", []) if v["version"] != version]
manifest[0]["versions"] = [entry] + versions
with open(path, "w", encoding="utf-8", newline="\n") as f:
    json.dump(manifest, f, indent=2, ensure_ascii=False)
    f.write("\n")
print(f"manifest.json: {version} -> {url}")
