#!/usr/bin/env python3
"""Seed a fresh hackpdm database idempotently for client smoke tests.

Usage: seed_smoke_data.py URL DB USER PASSWORD
"""
import base64
import sys
import xmlrpc.client

FILE_TYPES = (
    ("txt", "text file"), ("sldprt", "SolidWorks part"),
    ("sldasm", "SolidWorks assembly"), ("slddrw", "SolidWorks drawing"),
)
SMOKE_FILES = ("bracket.txt", "plate.txt", "readme.txt")
ASSEMBLY_GRAPH = (
    ("bolt.sldprt", 30_000, ()),
    ("plate.sldprt", 400_000, ()),
    ("arm.sldasm", 1_500_000, ("bolt.sldprt", "plate.sldprt")),
    ("frame.sldasm", 6_000_000, ("arm.sldasm", "bolt.sldprt")),
    ("frame.slddrw", 250_000, ("frame.sldasm",)),
)


def main() -> None:
    url, db, user, password = sys.argv[1:5]
    uid = xmlrpc.client.ServerProxy(f"{url}/xmlrpc/2/common", allow_none=True).authenticate(db, user, password, {})
    if not uid:
        sys.exit("authentication failed")
    models = xmlrpc.client.ServerProxy(f"{url}/xmlrpc/2/object", allow_none=True)

    def call(model, method, *args, **kwargs):
        return models.execute_kw(db, uid, password, model, method, list(args), kwargs)

    def ensure(model, domain, values):
        ids = call(model, "search", domain, limit=1)
        return ids[0] if ids else call(model, "create", values)

    def ensure_dir(name, parent_id=False):
        dom = [("name", "=", name), ("parent_id", "=", parent_id)]
        return ensure("hp.directory", dom, {"name": name, "parent_id": parent_id})

    root = ensure("hp.directory", [("name", "=", "root"), ("parent_id", "=", False)], {"name": "root"})
    if root != 1:
        sys.exit(f"root directory must be id 1 (the client loads hp.directory 1 as its root), got {root}")

    projects = ensure_dir("Projects", root)
    parts = ensure_dir("Parts", projects)
    ensure_dir("Library", root)
    assembly = ensure_dir("Assembly", projects)

    type_ids = {
        ext: ensure("hp.type", [("file_ext", "=", ext)], {"file_ext": ext, "description": desc})
        for ext, desc in FILE_TYPES
    }
    for prop in ("PartNum", "Description"):
        ensure("hp.property", [("name", "=", prop)], {"name": prop, "prop_type": "text", "active": True})
    ensure("hp.entry.name.filter", [("name_regex", "=", r"^~\$")],
           {"name_proto": "~$*", "name_regex": r"^~\$", "description": "SolidWorks lock file"})

    for name in SMOKE_FILES:
        entry = ensure("hp.entry", [("name", "=", name), ("dir_id", "=", parts)],
                       {"name": name, "dir_id": parts, "type_id": type_ids["txt"]})
        if not call("hp.version", "search_count", [("entry_id", "=", entry)]):
            data = base64.b64encode(f"hackpdm smoke test file {name}\n".encode()).decode()
            call("hp.version", "create", {"entry_id": entry, "dir_id": parts, "file_contents": data})

    latest = {}
    for name, size, children in ASSEMBLY_GRAPH:
        entry = ensure("hp.entry", [("name", "=", name), ("dir_id", "=", assembly)],
                       {"name": name, "dir_id": assembly, "type_id": type_ids[name.rsplit(".", 1)[1]]})
        found = call("hp.version", "search", [("entry_id", "=", entry)], limit=1, order="id desc")
        latest[name] = found[0] if found else call("hp.version", "create", {
            "entry_id": entry, "dir_id": assembly,
            "file_contents": base64.b64encode(name.encode().ljust(size, b".")).decode(),
            "child_ids": [(6, 0, [latest[c] for c in children])],
        })

    models_summary = (("directories", "hp.directory"), ("entries", "hp.entry"), ("versions", "hp.version"))
    print(f"seeded: { {k: call(m, 'search_count', []) for k, m in models_summary} }")


if __name__ == "__main__":
    main()
