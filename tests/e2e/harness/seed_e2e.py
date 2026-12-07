"""Deterministic, idempotent E2E vault and RBAC seeder via Odoo JSON-RPC."""

from __future__ import annotations

import base64
from dataclasses import dataclass
from typing import Any

from tests.e2e.harness.odoo_rpc import AuthenticatedSession, OdooJsonRpcClient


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
    found = rpc.execute_kw(model, "search", [domain], kwargs)
    if found:
        return int(found[0])
    create_kwargs = {"context": context} if context else None
    created = rpc.execute_kw(model, "create", [values], create_kwargs)
    return int(created)


def _lookup_xml_id(rpc: AuthenticatedSession, module: str, name: str) -> int:
    rows = rpc.execute_kw(
        "ir.model.data",
        "search_read",
        [[("module", "=", module), ("name", "=", name)]],
        {"fields": ["res_id"], "limit": 1},
    )
    if not rows:
        raise RuntimeError(f"Missing XML ID {module}.{name} in ir.model.data.")
    return int(rows[0]["res_id"])


def _ensure_user(
    rpc_admin: AuthenticatedSession,
    login: str,
    password: str,
    name: str,
    role: str,
    group_id: int,
) -> SeededUser:
    ctx = {"no_reset_password": True}
    found = rpc_admin.execute_kw(
        "res.users",
        "search",
        [[("login", "=", login), ("active", "in", [True, False])]],
        {"limit": 1},
    )
    if found:
        uid = int(found[0])
        rpc_admin.execute_kw(
            "res.users",
            "write",
            [[uid], {"name": name, "active": True, "password": password, "groups_id": [(6, 0, [group_id])]}],
            {"context": ctx},
        )
    else:
        uid = int(
            rpc_admin.execute_kw(
                "res.users",
                "create",
                [
                    {
                        "name": name,
                        "login": login,
                        "password": password,
                        "email": f"{login}@e2e.local",
                        "groups_id": [(6, 0, [group_id])],
                    }
                ],
                {"context": ctx},
            )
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
    found_versions = rpc_admin.execute_kw(
        "hp.version",
        "search",
        [[("entry_id", "=", entry_id)]],
        {"limit": 1, "order": "id desc"},
    )
    if found_versions:
        version_id = int(found_versions[0])
    else:
        vals: dict[str, Any] = {
            "entry_id": entry_id,
            "dir_id": dir_id,
            "file_contents": base64.b64encode(content).decode("ascii"),
        }
        if child_version_ids:
            vals["child_ids"] = [(6, 0, child_version_ids)]
        version_id = int(rpc_admin.execute_kw("hp.version", "create", [vals]))
    return entry_id, version_id


def seed_vault(rpc_admin: AuthenticatedSession) -> SeededVault:
    """Idempotently seed the E2E vault, RBAC users, lookups, files, release, and DAG."""
    # 1. Create root hp.directory FIRST so id=1 (client OdooLookupCache expects id=1).
    root_dir_id = _ensure_record(
        rpc_admin,
        "hp.directory",
        [("name", "=", "root"), ("parent_id", "=", False)],
        {"name": "root"},
    )
    if root_dir_id != 1:
        raise RuntimeError(
            f"Root hp.directory must have id=1 on a fresh E2E DB, got id={root_dir_id}."
        )

    # 2. Look up RBAC group IDs.
    group_viewer = _lookup_xml_id(rpc_admin, "hackpdm", "group_pdm_viewer")
    group_user = _lookup_xml_id(rpc_admin, "hackpdm", "group_pdm_user")
    group_admin = _lookup_xml_id(rpc_admin, "hackpdm", "group_pdm_admin")
    group_system = _lookup_xml_id(rpc_admin, "base", "group_system")

    # 3. Ensure 4 RBAC roles (+ second engineer for cross-user checkout isolation).
    viewer = _ensure_user(
        rpc_admin, "e2e_viewer", "E2eViewer!2026", "E2E Viewer", "viewer", group_viewer
    )
    engineer = _ensure_user(
        rpc_admin, "e2e_engineer", "E2eEngineer!2026", "E2E Engineer", "engineer", group_user
    )
    engineer2 = _ensure_user(
        rpc_admin, "e2e_engineer2", "E2eEngineer2!2026", "E2E Engineer 2", "engineer", group_user
    )
    pdm_admin = _ensure_user(
        rpc_admin, "e2e_pdm_admin", "E2ePdmAdmin!2026", "E2E PDM Admin", "pdm_admin", group_admin
    )
    sys_admin = _ensure_user(
        rpc_admin, "e2e_sys_admin", "E2eSysAdmin!2026", "E2E Sys Admin", "sys_admin", group_system
    )

    # Verify viewer did NOT inherit group_pdm_user from base.default_user.
    viewer_info = rpc_admin.execute_kw(
        "res.users", "read", [[viewer.uid], ["groups_id"]]
    )[0]
    viewer_groups = set(viewer_info.get("groups_id") or [])
    if group_user in viewer_groups or group_admin in viewer_groups:
        raise RuntimeError(
            f"e2e_viewer leaked elevated PDM groups: groups_id={sorted(viewer_groups)}"
        )

    # 4. Ensure workstation node.
    sample_node_id = _ensure_record(
        rpc_admin,
        "hp.node",
        [("name", "=", "e2e-seed-node")],
        {"name": "e2e-seed-node"},
    )

    # 5. Ensure categories, types, properties, category-property links, and name filters.
    cat_cad_id = _ensure_record(
        rpc_admin,
        "hp.category",
        [("name", "=", "CAD")],
        {
            "name": "CAD",
            "cat_description": "CAD parts, assemblies, and drawings",
            "track_version": True,
            "track_depends": True,
        },
    )
    cat_docs_id = _ensure_record(
        rpc_admin,
        "hp.category",
        [("name", "=", "Docs")],
        {
            "name": "Docs",
            "cat_description": "Engineering documents",
            "track_version": True,
            "track_depends": False,
        },
    )
    sample_categories = {"CAD": cat_cad_id, "Docs": cat_docs_id}

    type_specs = (
        ("txt", "Text file", cat_docs_id),
        ("sldprt", "SolidWorks part", cat_cad_id),
        ("sldasm", "SolidWorks assembly", cat_cad_id),
        ("slddrw", "SolidWorks drawing", cat_cad_id),
    )
    sample_types: dict[str, int] = {}
    for ext, desc, cat_id in type_specs:
        sample_types[ext] = _ensure_record(
            rpc_admin,
            "hp.type",
            [("file_ext", "=", ext)],
            {"file_ext": ext, "description": desc, "cat_id": cat_id},
        )

    prop_specs = (
        ("PartNum", "text"),
        ("Description", "text"),
        ("Weight", "number"),
    )
    sample_properties: dict[str, int] = {}
    for prop_name, prop_type in prop_specs:
        sample_properties[prop_name] = _ensure_record(
            rpc_admin,
            "hp.property",
            [("name", "=", prop_name)],
            {"name": prop_name, "prop_type": prop_type, "active": True},
        )
        _ensure_record(
            rpc_admin,
            "hp.category.property",
            [("cat_id", "=", cat_cad_id), ("prop_id", "=", sample_properties[prop_name])],
            {"cat_id": cat_cad_id, "prop_id": sample_properties[prop_name]},
        )

    filter_id = _ensure_record(
        rpc_admin,
        "hp.entry.name.filter",
        [("name_regex", "=", r"^~\$")],
        {
            "name_proto": "~$*",
            "name_regex": r"^~\$",
            "description": "SolidWorks lock file",
        },
    )
    sample_filters = {"~$*": filter_id}

    # 6. Ensure directory tree.
    projects_dir_id = _ensure_record(
        rpc_admin,
        "hp.directory",
        [("name", "=", "Projects"), ("parent_id", "=", root_dir_id)],
        {"name": "Projects", "parent_id": root_dir_id},
    )
    sub_dir_id = _ensure_record(
        rpc_admin,
        "hp.directory",
        [("name", "=", "Parts"), ("parent_id", "=", projects_dir_id)],
        {"name": "Parts", "parent_id": projects_dir_id},
    )
    assembly_dir_id = _ensure_record(
        rpc_admin,
        "hp.directory",
        [("name", "=", "Assembly"), ("parent_id", "=", projects_dir_id)],
        {"name": "Assembly", "parent_id": projects_dir_id},
    )
    library_dir_id = _ensure_record(
        rpc_admin,
        "hp.directory",
        [("name", "=", "Library"), ("parent_id", "=", root_dir_id)],
        {"name": "Library", "parent_id": root_dir_id},
    )
    deleted_dir_id = _ensure_record(
        rpc_admin,
        "hp.directory",
        [("name", "=", "ArchiveDeleted"), ("parent_id", "=", root_dir_id)],
        {"name": "ArchiveDeleted", "parent_id": root_dir_id, "deleted": True},
    )
    rpc_admin.execute_kw("hp.directory", "write", [[deleted_dir_id], {"deleted": True}])

    # 7. Ensure sample entries & versions.
    sample_entries: dict[str, int] = {}
    sample_versions: dict[str, int] = {}

    clean_eid, clean_vid = _ensure_entry_and_version(
        rpc_admin,
        "bracket.txt",
        sub_dir_id,
        sample_types["txt"],
        b"hackpdm e2e clean file bracket.txt\n",
    )
    sample_entries["clean"] = clean_eid
    sample_versions["clean"] = clean_vid

    co_eid, co_vid = _ensure_entry_and_version(
        rpc_admin,
        "locked_by_eng.txt",
        sub_dir_id,
        sample_types["txt"],
        b"hackpdm e2e checked out file locked_by_eng.txt\n",
    )
    sample_entries["checked_out_by_engineer"] = co_eid
    sample_versions["checked_out_by_engineer"] = co_vid

    # Ensure locked_by_eng.txt is checked out to e2e_engineer.
    co_row = rpc_admin.execute_kw("hp.entry", "read", [[co_eid], ["checkout_user"]])[0]
    co_holder = co_row.get("checkout_user")
    co_holder_id = co_holder[0] if isinstance(co_holder, (list, tuple)) and co_holder else None
    if co_holder_id != engineer.uid:
        if co_holder_id is not None:
            rpc_admin.execute_kw("hp.entry", "write", [[co_eid], {"is_checked_out": False}])
        eng_client = OdooJsonRpcClient(rpc_admin.client.base_url, rpc_admin.db)
        eng_sess = eng_client.authenticate(engineer.login, engineer.password)
        eng_sess.execute_kw("hp.version", "checkout_entry", [co_vid, sample_node_id])

    co2_eid, co2_vid = _ensure_entry_and_version(
        rpc_admin,
        "locked_by_other.txt",
        sub_dir_id,
        sample_types["txt"],
        b"hackpdm e2e checked out file locked_by_other.txt\n",
    )
    sample_entries["locked_by_other"] = co2_eid
    sample_versions["locked_by_other"] = co2_vid

    co2_row = rpc_admin.execute_kw("hp.entry", "read", [[co2_eid], ["checkout_user"]])[0]
    co2_holder = co2_row.get("checkout_user")
    co2_holder_id = co2_holder[0] if isinstance(co2_holder, (list, tuple)) and co2_holder else None
    if co2_holder_id != engineer2.uid:
        if co2_holder_id is not None:
            rpc_admin.execute_kw("hp.entry", "write", [[co2_eid], {"is_checked_out": False}])
        eng2_client = OdooJsonRpcClient(rpc_admin.client.base_url, rpc_admin.db)
        eng2_sess = eng2_client.authenticate(engineer2.login, engineer2.password)
        eng2_sess.execute_kw("hp.version", "checkout_entry", [co2_vid, sample_node_id])

    del_eid, del_vid = _ensure_entry_and_version(
        rpc_admin,
        "obsolete.txt",
        sub_dir_id,
        sample_types["txt"],
        b"hackpdm e2e logically deleted file obsolete.txt\n",
    )
    rpc_admin.execute_kw("hp.entry", "write", [[del_eid], {"deleted": True}])
    sample_entries["deleted"] = del_eid
    sample_versions["deleted"] = del_vid

    rel_eid, rel_vid = _ensure_entry_and_version(
        rpc_admin,
        "released_part.txt",
        sub_dir_id,
        sample_types["txt"],
        b"hackpdm e2e released part released_part.txt\n",
    )
    sample_entries["released"] = rel_eid
    sample_versions["released"] = rel_vid

    # Ensure hp.release.review + approved hp.release for released_part.txt.
    existing_reviews = rpc_admin.execute_kw(
        "hp.release.review",
        "search_read",
        [[("review_release_version_id", "=", rel_vid)]],
        {"fields": ["id", "reviewed", "release_id"], "limit": 1},
    )
    if existing_reviews:
        sample_review_id = int(existing_reviews[0]["id"])
        if not existing_reviews[0].get("reviewed"):
            decision = rpc_admin.execute_kw(
                "hp.release.review",
                "reviewer_decision",
                [sample_review_id, True, "E2E initial release"],
            )
            sample_release_id = int(decision["release_id"])
        else:
            rel_val = existing_reviews[0].get("release_id")
            sample_release_id = int(rel_val[0] if isinstance(rel_val, (list, tuple)) else rel_val)
    else:
        sample_review_id = int(
            rpc_admin.execute_kw(
                "hp.release.review",
                "create",
                [
                    {
                        "review_release_version_id": rel_vid,
                        "review_user_id": engineer.uid,
                        "release_note": "E2E seed release review",
                    }
                ],
            )
        )
        decision = rpc_admin.execute_kw(
            "hp.release.review",
            "reviewer_decision",
            [sample_review_id, True, "E2E initial release"],
        )
        sample_release_id = int(decision["release_id"])

    # 8. Seed assembly dependency DAG bottom-up.
    dag_specs = (
        ("bolt.sldprt", "sldprt", 30_000, []),
        ("plate.sldprt", "sldprt", 400_000, []),
        ("arm.sldasm", "sldasm", 1_500_000, ["bolt.sldprt", "plate.sldprt"]),
        ("frame.sldasm", "sldasm", 6_000_000, ["arm.sldasm", "bolt.sldprt"]),
        ("frame.slddrw", "slddrw", 250_000, ["frame.sldasm"]),
    )
    for fname, ext, size, children in dag_specs:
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

    # 9. Verify hp.settings key-value records.
    def _ensure_setting(name: str, setting_type: str, field_name: str, value: Any) -> None:
        ids = rpc_admin.execute_kw("hp.settings", "search", [[("name", "=", name)]], {"limit": 1})
        if ids:
            rpc_admin.execute_kw("hp.settings", "write", [ids, {"type": setting_type, field_name: value}])
        else:
            rpc_admin.execute_kw(
                "hp.settings",
                "create",
                [{"name": name, "type": setting_type, field_name: value}],
            )

    _ensure_setting("restrict_properties", "bool", "bool_value", True)
    _ensure_setting("restrict_types", "bool", "bool_value", True)
    _ensure_setting("client_version", "char", "char_value", ">=1.1.0, <2.0.0")

    return SeededVault(
        viewer=viewer,
        engineer=engineer,
        engineer2=engineer2,
        pdm_admin=pdm_admin,
        sys_admin=sys_admin,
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
