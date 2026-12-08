"""Deterministic, idempotent E2E vault seeder and shared HackPDM Odoo helpers."""

from __future__ import annotations

from contextlib import contextmanager, suppress
from dataclasses import dataclass
import struct
from typing import Any, Iterable, Iterator
from uuid import uuid4
import zlib

from tests.e2e.harness.odoo_rpc import AuthenticatedSession, OdooJsonRpcClient, b64_encode


SETTINGS_VALUE_FIELDS: dict[str, str] = {
    "bool": "bool_value",
    "int": "int_value",
    "char": "char_value",
    "float": "float_value",
}
_SETTINGS_READ_FIELDS = ["id", "name", "type", *SETTINGS_VALUE_FIELDS.values()]


def unique_name(prefix: str, ext: str = "") -> str:
    return f"{prefix}_{uuid4().hex[:8]}{ext}"


def make_1x1_png() -> bytes:
    def _chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0)
    idat = zlib.compress(b"\x00\xff\x00\x00")
    return b"\x89PNG\r\n\x1a\n" + _chunk(b"IHDR", ihdr) + _chunk(b"IDAT", idat) + _chunk(b"IEND", b"")


TINY_PNG_BYTES = make_1x1_png()
TINY_PNG_B64 = b64_encode(TINY_PNG_BYTES)


def _create_version(
    sess: AuthenticatedSession,
    entry_id: int,
    dir_id: int,
    content: bytes,
    preview_b64: str | None = None,
    child_version_ids: list[int] | None = None,
) -> int:
    vals: dict[str, Any] = {"entry_id": entry_id, "dir_id": dir_id, "file_contents": b64_encode(content)}
    if preview_b64 is not None:
        vals["preview_image"] = preview_b64
    if child_version_ids:
        vals["child_ids"] = [(6, 0, child_version_ids)]
    return int(sess.create("hp.version", vals))


def create_entry_with_version(
    sess: AuthenticatedSession,
    dir_id: int,
    name: str,
    type_id: int,
    content: bytes = b"hackpdm e2e payload\n",
    preview_b64: str | None = None,
    child_version_ids: list[int] | None = None,
) -> tuple[int, int]:
    entry_id = int(sess.create("hp.entry", {"name": name, "dir_id": dir_id, "type_id": type_id}))
    ver_id = _create_version(sess, entry_id, dir_id, content, preview_b64, child_version_ids)
    return entry_id, ver_id


def safe_permanent_delete(admin_sess: AuthenticatedSession, entry_ids: Iterable[int]) -> None:
    ids = [int(i) for i in entry_ids if i]
    if ids:
        with suppress(Exception):
            admin_sess.execute_kw("hp.entry", "permanent_delete", [ids])


def safe_unlink(admin_sess: AuthenticatedSession, model: str, rec_ids: Iterable[int]) -> None:
    ids = [int(i) for i in rec_ids if i]
    if ids:
        with suppress(Exception):
            existing = admin_sess.search(model, [("id", "in", ids)])
            if existing:
                admin_sess.unlink(model, existing)


def ensure_hp_setting(
    admin_sess: AuthenticatedSession,
    name: str,
    setting_type: str,
    value: Any,
    field_name: str | None = None,
) -> None:
    val_field = field_name or SETTINGS_VALUE_FIELDS[setting_type]
    ids = admin_sess.search("hp.settings", [("name", "=", name)], limit=1)
    if ids:
        admin_sess.write("hp.settings", ids, {"type": setting_type, val_field: value})
    else:
        admin_sess.create("hp.settings", {"name": name, "type": setting_type, val_field: value})


def snapshot_hp_settings(
    admin_sess: AuthenticatedSession, names: Iterable[str]
) -> dict[str, dict[str, Any]]:
    rows = admin_sess.search_read("hp.settings", [("name", "in", list(names))], fields=_SETTINGS_READ_FIELDS)
    return {row["name"]: row for row in rows}


def restore_hp_settings(
    admin_sess: AuthenticatedSession, originals: dict[str, dict[str, Any]]
) -> None:
    for row in originals.values():
        stype = row.get("type") or ""
        field_name = SETTINGS_VALUE_FIELDS.get(stype)
        vals: dict[str, Any] = {}
        if stype:
            vals["type"] = stype
        if field_name:
            vals[field_name] = row.get(field_name)
        if vals:
            admin_sess.write("hp.settings", row["id"], vals)


@contextmanager
def temporary_hp_settings(
    admin_sess: AuthenticatedSession,
    overrides: dict[str, tuple[str, str, Any]],
) -> Iterator[None]:
    """Temporarily update or create hp.settings keys and restore exact prior state on exit.

    ``overrides`` maps ``setting_name -> (setting_type, field_name, new_value)``,
    e.g. ``{"client_version": ("char", "char_value", ">=99.0.0")}``.
    """
    by_name = snapshot_hp_settings(admin_sess, overrides.keys())
    created_ids: list[int] = []
    try:
        for name, (stype, field_name, new_val) in overrides.items():
            if name in by_name:
                admin_sess.write("hp.settings", by_name[name]["id"], {"type": stype, field_name: new_val})
            else:
                created_ids.append(
                    int(admin_sess.create("hp.settings", {"name": name, "type": stype, field_name: new_val}))
                )
        yield
    finally:
        first_err: Exception | None = None
        for cleanup_op in (
            *(lambda o=orig: restore_hp_settings(admin_sess, {o["name"]: o}) for orig in by_name.values()),
            *(lambda c=cid: admin_sess.unlink("hp.settings", c) for cid in created_ids),
        ):
            try:
                cleanup_op()
            except Exception as exc:
                first_err = first_err or exc
        if first_err is not None:
            raise first_err


@dataclass(frozen=True)
class SeededUser:
    uid: int
    login: str
    password: str
    name: str
    role: str


@dataclass
class SeededVault:
    viewer: SeededUser
    engineer: SeededUser
    engineer2: SeededUser
    pdm_admin: SeededUser
    sys_admin: SeededUser
    root_dir_id: int
    projects_dir_id: int
    sub_dir_id: int
    assembly_dir_id: int
    library_dir_id: int
    deleted_dir_id: int
    sample_entries: dict[str, int]
    sample_versions: dict[str, int]
    sample_types: dict[str, int]
    sample_properties: dict[str, int]
    sample_categories: dict[str, int]
    sample_filters: dict[str, int]
    sample_node_id: int
    sample_release_id: int
    sample_review_id: int


def _ensure_record(
    rpc: AuthenticatedSession,
    model: str,
    domain: list[Any],
    values: dict[str, Any],
    context: dict[str, Any] | None = None,
) -> int:
    kwargs: dict[str, Any] = {"limit": 1}
    if context:
        kwargs["context"] = context
    found = rpc.search(model, domain, **kwargs)
    return int(found[0]) if found else int(rpc.create(model, values, context=context))


def _ensure_user(
    rpc_admin: AuthenticatedSession, login: str, password: str, name: str, role: str, group_id: int
) -> SeededUser:
    ctx = {"no_reset_password": True}
    common = {"name": name, "password": password, "groups_id": [(6, 0, [group_id])]}
    found = rpc_admin.search("res.users", [("login", "=", login), ("active", "in", [True, False])], limit=1)
    if found:
        uid = int(found[0])
        rpc_admin.write("res.users", uid, {**common, "active": True}, context=ctx)
    else:
        uid = int(
            rpc_admin.create("res.users", {**common, "login": login, "email": f"{login}@e2e.local"}, context=ctx)
        )
    return SeededUser(uid=uid, login=login, password=password, name=name, role=role)


def _ensure_entry_and_version(
    rpc_admin: AuthenticatedSession,
    name: str,
    dir_id: int,
    type_id: int,
    content: bytes,
    child_version_ids: list[int] | None = None,
) -> tuple[int, int]:
    entry_id = _ensure_record(
        rpc_admin,
        "hp.entry",
        [("name", "=", name), ("dir_id", "=", dir_id)],
        {"name": name, "dir_id": dir_id, "type_id": type_id},
    )
    found_versions = rpc_admin.search("hp.version", [("entry_id", "=", entry_id)], limit=1, order="id desc")
    if found_versions:
        return entry_id, int(found_versions[0])
    return entry_id, _create_version(rpc_admin, entry_id, dir_id, content, child_version_ids=child_version_ids)


def _ensure_checked_out(
    rpc_admin: AuthenticatedSession, entry_id: int, version_id: int, user: SeededUser, node_id: int
) -> None:
    holder_id = rpc_admin.read_m2o_id("hp.entry", entry_id, "checkout_user")
    if holder_id == user.uid:
        return
    if holder_id is not None:
        rpc_admin.write("hp.entry", entry_id, {"is_checked_out": False})
    user_sess = OdooJsonRpcClient(rpc_admin.client.base_url, rpc_admin.db).authenticate(user.login, user.password)
    user_sess.execute_kw("hp.version", "checkout_entry", [version_id, node_id])


def approve_release_review(
    sess: AuthenticatedSession,
    version_id: int,
    reviewer_uid: int,
    note: str = "approved",
    release_note: str = "E2E release review",
    **extra: Any,
) -> tuple[int, int]:
    """Create an hp.release.review and approve it, returning (review_id, release_id)."""
    vals = {
        "review_release_version_id": version_id,
        "review_user_id": reviewer_uid,
        "release_note": release_note,
        **extra,
    }
    review_id = int(sess.create("hp.release.review", vals))
    decision = sess.execute_kw("hp.release.review", "reviewer_decision", [review_id, True, note])
    return review_id, int(decision["release_id"])


def _ensure_approved_release(
    rpc_admin: AuthenticatedSession,
    version_id: int,
    reviewer_uid: int,
) -> tuple[int, int]:
    existing = rpc_admin.search_read(
        "hp.release.review",
        [("review_release_version_id", "=", version_id)],
        fields=["id", "reviewed", "release_id"],
        limit=1,
    )
    if existing:
        review_id = int(existing[0]["id"])
        if existing[0].get("reviewed"):
            rel_val = existing[0].get("release_id")
            return review_id, int(rel_val[0] if isinstance(rel_val, (list, tuple)) else rel_val)
        decision = rpc_admin.execute_kw(
            "hp.release.review", "reviewer_decision", [review_id, True, "E2E initial release"]
        )
        return review_id, int(decision["release_id"])
    return approve_release_review(
        rpc_admin, version_id, reviewer_uid, note="E2E initial release", release_note="E2E seed release review"
    )


def seed_vault(rpc_admin: AuthenticatedSession) -> SeededVault:
    """Idempotently seed the E2E vault, RBAC users, lookups, files, release, and DAG."""
    # 1. Create root hp.directory FIRST so id=1 (client OdooLookupCache expects id=1).
    root_dir_id = _ensure_record(
        rpc_admin, "hp.directory", [("name", "=", "root"), ("parent_id", "=", False)], {"name": "root"}
    )
    if root_dir_id != 1:
        raise RuntimeError(f"Root hp.directory must have id=1 on a fresh E2E DB, got id={root_dir_id}.")

    # 2. Look up RBAC group IDs and ensure 4 RBAC roles (+ second engineer for checkout isolation).
    groups = {
        key: int(rpc_admin.lookup_xml_id(mod, xml_name))
        for key, mod, xml_name in (
            ("viewer", "hackpdm", "group_pdm_viewer"),
            ("engineer", "hackpdm", "group_pdm_user"),
            ("pdm_admin", "hackpdm", "group_pdm_admin"),
            ("sys_admin", "base", "group_system"),
        )
    }
    users = {
        key: _ensure_user(rpc_admin, login, pw, label, role, groups[role])
        for key, login, pw, label, role in (
            ("viewer", "e2e_viewer", "E2eViewer!2026", "E2E Viewer", "viewer"),
            ("engineer", "e2e_engineer", "E2eEngineer!2026", "E2E Engineer", "engineer"),
            ("engineer2", "e2e_engineer2", "E2eEngineer2!2026", "E2E Engineer 2", "engineer"),
            ("pdm_admin", "e2e_pdm_admin", "E2ePdmAdmin!2026", "E2E PDM Admin", "pdm_admin"),
            ("sys_admin", "e2e_sys_admin", "E2eSysAdmin!2026", "E2E Sys Admin", "sys_admin"),
        )
    }

    # Verify viewer did NOT inherit group_pdm_user from base.default_user.
    viewer_groups = set(rpc_admin.read_one("res.users", users["viewer"].uid, ["groups_id"]).get("groups_id") or [])
    if groups["engineer"] in viewer_groups or groups["pdm_admin"] in viewer_groups:
        raise RuntimeError(f"e2e_viewer leaked elevated PDM groups: groups_id={sorted(viewer_groups)}")

    # 3. Ensure workstation node, categories, types, properties, and name filters.
    sample_node_id = _ensure_record(rpc_admin, "hp.node", [("name", "=", "e2e-seed-node")], {"name": "e2e-seed-node"})
    sample_categories = {
        name: _ensure_record(
            rpc_admin, "hp.category", [("name", "=", name)],
            {"name": name, "cat_description": desc, "track_version": True, "track_depends": track_deps},
        )
        for name, desc, track_deps in (
            ("CAD", "CAD parts, assemblies, and drawings", True),
            ("Docs", "Engineering documents", False),
        )
    }
    sample_types = {
        ext: _ensure_record(
            rpc_admin, "hp.type", [("file_ext", "=", ext)],
            {"file_ext": ext, "description": desc, "cat_id": sample_categories[cat_name]},
        )
        for ext, desc, cat_name in (
            ("txt", "Text file", "Docs"),
            ("sldprt", "SolidWorks part", "CAD"),
            ("sldasm", "SolidWorks assembly", "CAD"),
            ("slddrw", "SolidWorks drawing", "CAD"),
        )
    }
    sample_properties: dict[str, int] = {}
    for prop_name, prop_type in (("PartNum", "text"), ("Description", "text"), ("Weight", "number")):
        pid = _ensure_record(
            rpc_admin, "hp.property", [("name", "=", prop_name)],
            {"name": prop_name, "prop_type": prop_type, "active": True},
        )
        sample_properties[prop_name] = pid
        _ensure_record(
            rpc_admin, "hp.category.property",
            [("cat_id", "=", sample_categories["CAD"]), ("prop_id", "=", pid)],
            {"cat_id": sample_categories["CAD"], "prop_id": pid},
        )
    sample_filters = {
        "~$*": _ensure_record(
            rpc_admin, "hp.entry.name.filter", [("name_regex", "=", r"^~\$")],
            {"name_proto": "~$*", "name_regex": r"^~\$", "description": "SolidWorks lock file"},
        )
    }

    # 4. Ensure directory tree.
    def _ensure_dir(name: str, parent_id: int, deleted: bool = False) -> int:
        vals: dict[str, Any] = {"name": name, "parent_id": parent_id}
        if deleted:
            vals["deleted"] = True
        return _ensure_record(rpc_admin, "hp.directory", [("name", "=", name), ("parent_id", "=", parent_id)], vals)

    projects_dir_id = _ensure_dir("Projects", root_dir_id)
    sub_dir_id = _ensure_dir("Parts", projects_dir_id)
    assembly_dir_id = _ensure_dir("Assembly", projects_dir_id)
    library_dir_id = _ensure_dir("Library", root_dir_id)
    deleted_dir_id = _ensure_dir("ArchiveDeleted", root_dir_id, deleted=True)
    rpc_admin.write("hp.directory", deleted_dir_id, {"deleted": True})

    # 5. Ensure sample text entries, checkouts, deleted entry, and approved release.
    sample_entries: dict[str, int] = {}
    sample_versions: dict[str, int] = {}
    for key, fname, body in (
        ("clean", "bracket.txt", b"hackpdm e2e clean file bracket.txt\n"),
        ("checked_out_by_engineer", "locked_by_eng.txt", b"hackpdm e2e checked out file locked_by_eng.txt\n"),
        ("locked_by_other", "locked_by_other.txt", b"hackpdm e2e checked out file locked_by_other.txt\n"),
        ("deleted", "obsolete.txt", b"hackpdm e2e logically deleted file obsolete.txt\n"),
        ("released", "released_part.txt", b"hackpdm e2e released part released_part.txt\n"),
    ):
        sample_entries[key], sample_versions[key] = _ensure_entry_and_version(
            rpc_admin, fname, sub_dir_id, sample_types["txt"], body
        )

    _ensure_checked_out(
        rpc_admin, sample_entries["checked_out_by_engineer"], sample_versions["checked_out_by_engineer"],
        users["engineer"], sample_node_id,
    )
    _ensure_checked_out(
        rpc_admin, sample_entries["locked_by_other"], sample_versions["locked_by_other"],
        users["engineer2"], sample_node_id,
    )
    rpc_admin.write("hp.entry", sample_entries["deleted"], {"deleted": True})
    sample_review_id, sample_release_id = _ensure_approved_release(
        rpc_admin, sample_versions["released"], users["engineer"].uid
    )

    # 6. Seed assembly dependency DAG bottom-up.
    for fname, ext, size, children in (
        ("bolt.sldprt", "sldprt", 30_000, ()),
        ("plate.sldprt", "sldprt", 400_000, ()),
        ("arm.sldasm", "sldasm", 1_500_000, ("bolt.sldprt", "plate.sldprt")),
        ("frame.sldasm", "sldasm", 6_000_000, ("arm.sldasm", "bolt.sldprt")),
        ("frame.slddrw", "slddrw", 250_000, ("frame.sldasm",)),
    ):
        eid, vid = _ensure_entry_and_version(
            rpc_admin,
            fname,
            assembly_dir_id,
            sample_types[ext],
            fname.encode("ascii").ljust(size, b"."),
            child_version_ids=[sample_versions[c] for c in children],
        )
        sample_entries[fname] = eid
        sample_versions[fname] = vid

    # 7. Ensure hp.settings key-value records.
    for sname, stype, sval in (
        ("restrict_properties", "bool", True),
        ("restrict_types", "bool", True),
        ("client_version", "char", ">=1.1.0, <2.0.0"),
    ):
        ensure_hp_setting(rpc_admin, sname, stype, sval)

    return SeededVault(
        **users,
        root_dir_id=root_dir_id,
        projects_dir_id=projects_dir_id,
        sub_dir_id=sub_dir_id,
        assembly_dir_id=assembly_dir_id,
        library_dir_id=library_dir_id,
        deleted_dir_id=deleted_dir_id,
        sample_entries=sample_entries,
        sample_versions=sample_versions,
        sample_types=sample_types,
        sample_properties=sample_properties,
        sample_categories=sample_categories,
        sample_filters=sample_filters,
        sample_node_id=sample_node_id,
        sample_release_id=sample_release_id,
        sample_review_id=sample_review_id,
    )
