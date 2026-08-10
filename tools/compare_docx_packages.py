from __future__ import annotations

import hashlib
import sys
import zipfile
from pathlib import Path


def inventory(path):
    with zipfile.ZipFile(path) as archive:
        return {
            item.filename: hashlib.sha256(archive.read(item.filename)).hexdigest()
            for item in archive.infolist()
        }


left = inventory(Path(sys.argv[1]))
right = inventory(Path(sys.argv[2]))
for name in sorted(set(left) | set(right)):
    if left.get(name) != right.get(name):
        print(name)
