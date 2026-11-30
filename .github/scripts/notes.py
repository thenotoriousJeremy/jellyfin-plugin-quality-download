"""Print the release notes for a version from CHANGELOG.md."""
import sys

from common import notes

print(notes(sys.argv[1]))
