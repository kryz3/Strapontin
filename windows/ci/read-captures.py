#!/usr/bin/env python3
"""Extrait les captures d'un journal de la CI Windows (voir show-captures.ps1) : read-captures.py journal.txt dossier"""
import base64, os, re, sys

log, out = sys.argv[1], sys.argv[2]
os.makedirs(out, exist_ok=True)
name, chunks = None, []
for line in open(log, encoding="utf-8", errors="replace"):
    line = re.sub(r"^\S+Z ", "", line.rstrip("\n"))
    if line.startswith("CAPTURE-BEGIN "):
        name, chunks = line.split(" ", 1)[1].strip(), []
    elif line.startswith("CAPTURE-END ") and name:
        with open(os.path.join(out, name + ".jpg"), "wb") as f:
            f.write(base64.b64decode("".join(chunks)))
        print(os.path.join(out, name + ".jpg"))
        name = None
    elif name:
        chunks.append(line.strip())
