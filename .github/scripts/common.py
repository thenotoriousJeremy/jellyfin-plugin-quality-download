"""Shared helpers for the release scripts: plugin details from manifest.json, targetAbi from build.yaml."""
import json
import os
import re

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))


def plugin():
    with open(os.path.join(ROOT, "manifest.json"), encoding="utf-8") as f:
        return json.load(f)[0]


def target_abi():
    with open(os.path.join(ROOT, "build.yaml"), encoding="utf-8") as f:
        return re.search(r'^targetAbi:\s*"?([0-9.]+)"?', f.read(), re.M).group(1)


def notes(version):
    """The CHANGELOG.md section for a version ("## 1.5.0" or "## [1.5.0]"), without its heading."""
    short = re.sub(r"(\.0)+$", "", version) if version.count(".") == 3 else version
    with open(os.path.join(ROOT, "CHANGELOG.md"), encoding="utf-8") as f:
        text = f.read()
    for v in (version, short, ".".join(version.split(".")[:3])):
        m = re.search(r"^## \[?" + re.escape(v) + r"\]?[^\n]*\n(.*?)(?=^## |\Z)", text, re.M | re.S)
        if m:
            return m.group(1).strip()
    return f"Version {version}."
