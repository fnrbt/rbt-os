#!/usr/bin/env python3
import hashlib
import json
import sys

import pefile

pe = pefile.PE(sys.argv[1])
imports = {}
for module in getattr(pe, 'DIRECTORY_ENTRY_IMPORT', []):
    imports[module.dll.decode('ascii')] = [
        item.name.decode('ascii') if item.name else {'ordinal': item.ordinal}
        for item in module.imports
    ]

resources = []
def walk(directory, path):
    for entry in directory.entries:
        key = str(entry.name) if entry.name is not None else entry.id
        if hasattr(entry, 'directory'):
            walk(entry.directory, path + [key])
        else:
            data = entry.data.struct
            content = pe.get_data(data.OffsetToData, data.Size)
            resources.append({'path': path + [key], 'size': data.Size,
                              'codepage': data.CodePage,
                              'sha256': hashlib.sha256(content).hexdigest()})

if hasattr(pe, 'DIRECTORY_ENTRY_RESOURCE'):
    walk(pe.DIRECTORY_ENTRY_RESOURCE, [])
print(json.dumps({'imports': imports, 'resources': resources}, indent=2))
