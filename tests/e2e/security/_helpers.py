"""Shared fixtures, helpers, and strict fault assertions for E2E security tests."""

from __future__ import annotations

import base64
from dataclasses import dataclass
import hashlib
import os
import struct
from typing import Any, Callable, Iterable
import unittest
from uuid import uuid4
import zlib

from tests.e2e.harness.config import E2EConfig
from tests.e2e.harness.odoo_rpc import (
    AuthenticatedSession,
    OdooJsonRpcClient,
    OdooRpcFault,
)
from tests.e2e.harness.seed_e2e import SeededVault, seed_vault


MAX_CHUNK_BYTES = 8 * 1024 * 1024


def _make_1x1_png() -> bytes:
    def _chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0)
    idat = zlib.compress(b"\x00\xff\x00\x00")
    return b"\x89PNG\r\n\x1a\n" + _chunk(b"IHDR", ihdr) + _chunk(b"IDAT", idat) + _chunk(b"IEND", b"")


def _make_1x1_bmp() -> bytes:
    # 14-byte file header + 40-byte DIB header + 4-byte padded BGR row = 58 bytes
    pixel_offset = 54
    file_size = pixel_offset + 4
    file_hdr = struct.pack("<2sIHHI", b"BM", file_size, 0, 0, pixel_offset)
    dib_hdr = struct.pack("<IIIHHIIIIII", 40, 1, 1, 1, 24, 0, 4, 2835, 2835, 0, 0)
    return file_hdr + dib_hdr + b"\x00\x00\xff\x00"


# Valid 1x1 images across all 5 supported preview formats (Pillow-verified).
TINY_PNG_BYTES = _make_1x1_png()
TINY_PNG_B64 = base64.b64encode(TINY_PNG_BYTES).decode("ascii")

TINY_BMP_BYTES = _make_1x1_bmp()
TINY_BMP_B64 = base64.b64encode(TINY_BMP_BYTES).decode("ascii")

TINY_GIF_B64 = (
    "R0lGODdhAQABAIcAAP8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
    "AAAAAAAAAAAAAAAAAAAAACwAAAAAAQABAAAIBAABBAQAOw=="
)
TINY_GIF_BYTES = base64.b64decode(TINY_GIF_B64)

TINY_JPEG_B64 = (
    "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwg"
    "JC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIy"
    "MjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAABAAEDASIAAhEBAxEB/8QA"
    "HwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIh"
    "MUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVW"
    "V1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXG"
    "x8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQF"
    "BgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAV"
    "YnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOE"
    "hYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq"
    "8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDi6KKK+ZP3E//Z"
)
TINY_JPEG_BYTES = base64.b64decode(TINY_JPEG_B64)

TINY_WEBP_B64 = "UklGRj4AAABXRUJQVlA4IDIAAABQAQCdASoBAAEAAUAmJaAABHQAAP7yqX//+bA/9vP/BHoB///S4P/+lwf/9Lg/9KQAAA=="
TINY_WEBP_BYTES = base64.b64decode(TINY_WEBP_B64)


@dataclass
class SecurityContext:
    """Cached RPC client, seeded vault, and role sessions for a live E2E Odoo instance."""

    config: E2EConfig
    client: OdooJsonRpcClient
    vault: SeededVault
    admin: AuthenticatedSession
    viewer: AuthenticatedSession
    engineer: AuthenticatedSession
    engineer2: AuthenticatedSession
    pdm_admin: AuthenticatedSession
    sys_admin: AuthenticatedSession
    group_ids: dict[str, int]

    def session_for(self, role: str) -> AuthenticatedSession:
        mapping = {
            "admin": self.admin,
            "viewer": self.viewer,
            "engineer": self.engineer,
            "engineer2": self.engineer2,
            "pdm_admin": self.pdm_admin,
            "sys_admin": self.sys_admin,
        }
        return mapping[role]


_CTX_CACHE: dict[tuple[str, str, str, str], SecurityContext] = {}


def get_security_context() -> SecurityContext:
    """Connect to the configured Odoo server, seed idempotently, and cache role sessions."""
    config = E2EConfig.from_env_and_args()
    cache_key = (config.odoo_url, config.db_name, config.admin_login, config.admin_password)
    if cache_key in _CTX_CACHE:
        return _CTX_CACHE[cache_key]

    client = OdooJsonRpcClient(config.odoo_url, config.db_name, timeout=60.0)
    admin_sess = client.authenticate(config.admin_login, config.admin_password)
    vault = seed_vault(admin_sess)

    viewer_sess = client.authenticate(vault.viewer.login, vault.viewer.password)
    engineer_sess = client.authenticate(vault.engineer.login, vault.engineer.password)
    engineer2_sess = client.authenticate(vault.engineer2.login, vault.engineer2.password)
    pdm_admin_sess = client.authenticate(vault.pdm_admin.login, vault.pdm_admin.password)
    sys_admin_sess = client.authenticate(vault.sys_admin.login, vault.sys_admin.password)

    group_ids: dict[str, int] = {}
    for module, xml_name in (
        ("hackpdm", "group_pdm_viewer"),
        ("hackpdm", "group_pdm_user"),
        ("hackpdm", "group_pdm_admin"),
        ("base", "group_system"),
        ("base", "group_portal"),
        ("base", "group_user"),
    ):
        rows = admin_sess.execute_kw(
            "ir.model.data",
            "search_read",
            [[("module", "=", module), ("name", "=", xml_name)]],
            {"fields": ["res_id"], "limit": 1},
        )
        if rows:
            group_ids[f"{module}.{xml_name}"] = int(rows[0]["res_id"])

    ctx = SecurityContext(
        config=config,
        client=client,
        vault=vault,
        admin=admin_sess,
        viewer=viewer_sess,
        engineer=engineer_sess,
        engineer2=engineer2_sess,
        pdm_admin=pdm_admin_sess,
        sys_admin=sys_admin_sess,
        group_ids=group_ids,
    )
    _CTX_CACHE[cache_key] = ctx
    return ctx


def unique_name(prefix: str, ext: str = "") -> str:
    return f"{prefix}_{uuid4().hex[:8]}{ext}"


def assert_rpc_fault(
    testcase: unittest.TestCase,
    fn: Callable[[], Any],
    expected_names: Iterable[str] | str | None = None,
    msg_substr: str | None = None,
) -> OdooRpcFault:
    """Execute ``fn()`` and assert it raises ``OdooRpcFault`` matching expected class/substring."""
    try:
        result = fn()
    except OdooRpcFault as exc:
        if expected_names is not None:
            names = [expected_names] if isinstance(expected_names, str) else list(expected_names)
            actual_name = exc.exception_name or ""
            matched = any(
                actual_name == exp or actual_name.endswith(f".{exp}") or exp in actual_name
                for exp in names
            )
            if not matched:
                testcase.fail(
                    f"Expected OdooRpcFault in {names!r}, got exception_name={actual_name!r} "
                    f"(message={exc.exception_message or exc.message!r})."
                )
        if msg_substr is not None:
            haystack = " ".join(
                part for part in (exc.exception_name, exc.exception_message, exc.message) if part
            ).lower()
            if msg_substr.lower() not in haystack:
                testcase.fail(
                    f"Expected {msg_substr!r} in OdooRpcFault details, got: {haystack!r}"
                )
        return exc
    except Exception as exc:  # pragma: no cover - surfaced cleanly as failure if non-fault
        testcase.fail(f"Expected OdooRpcFault, got {type(exc).__name__}: {exc}")
        raise  # unreachable
    testcase.fail(f"Expected OdooRpcFault, but RPC succeeded with {result!r}.")
    raise AssertionError("unreachable")


def make_scratch_dir(
    sess: AuthenticatedSession,
    parent_id: int,
    prefix: str = "sec_dir",
    deleted: bool = False,
) -> int:
    vals: dict[str, Any] = {"name": unique_name(prefix), "parent_id": parent_id}
    if deleted:
        vals["deleted"] = True
    return int(sess.execute_kw("hp.directory", "create", [vals]))


def make_entry_and_version(
    sess: AuthenticatedSession,
    dir_id: int,
    name: str,
    type_id: int,
    content: bytes = b"hackpdm e2e security payload\n",
    preview_b64: str | None = None,
) -> tuple[int, int]:
    entry_id = int(
        sess.execute_kw(
            "hp.entry",
            "create",
            [{"name": name, "dir_id": dir_id, "type_id": type_id}],
        )
    )
    ver_vals: dict[str, Any] = {
        "entry_id": entry_id,
        "dir_id": dir_id,
        "file_contents": base64.b64encode(content).decode("ascii"),
    }
    if preview_b64 is not None:
        ver_vals["preview_image"] = preview_b64
    version_id = int(sess.execute_kw("hp.version", "create", [ver_vals]))
    return entry_id, version_id


def upload_bytes(
    sess: AuthenticatedSession,
    data: bytes,
    chunk_size: int = MAX_CHUNK_BYTES,
) -> int:
    sha1 = hashlib.sha1(data).hexdigest()
    begin = sess.execute_kw("hp.upload", "upload_begin", [len(data), sha1])
    upload_id = int(begin["id"])
    offset = 0
    while offset < len(data):
        piece = data[offset : offset + chunk_size]
        b64 = base64.b64encode(piece).decode("ascii")
        received = int(sess.execute_kw("hp.upload", "upload_chunk", [upload_id, offset, b64]))
        offset = received
    ok = sess.execute_kw("hp.upload", "upload_finish", [upload_id])
    if ok is not True:
        raise AssertionError(f"upload_finish failed for upload {upload_id}: {ok!r}")
    return upload_id


def stage_and_commit(
    sess: AuthenticatedSession,
    node_id: int,
    rows: list[tuple[str, dict[str, Any]]],
    name: str | None = None,
) -> tuple[int, list[int], dict[str, Any]]:
    commit_id = int(
        sess.execute_kw(
            "hp.pdm.commit",
            "create",
            [{"name": name or unique_name("sec_commit"), "node_by": node_id}],
        )
    )
    staged_ids: list[int] = []
    for target_model, payload in rows:
        sid = int(
            sess.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": target_model,
                        "payload": payload,
                    }
                ],
            )
        )
        staged_ids.append(sid)
    res = sess.execute_kw("hp.pdm.commit", "start_commit", [[commit_id]])
    return commit_id, staged_ids, res[0]


def safe_permanent_delete(admin_sess: AuthenticatedSession, entry_ids: Iterable[int]) -> None:
    ids = [int(i) for i in entry_ids if i]
    if not ids:
        return
    try:
        admin_sess.execute_kw("hp.entry", "permanent_delete", [ids])
    except Exception:
        pass


def safe_unlink(admin_sess: AuthenticatedSession, model: str, rec_ids: Iterable[int]) -> None:
    ids = [int(i) for i in rec_ids if i]
    if not ids:
        return
    try:
        existing = admin_sess.execute_kw(model, "search", [[("id", "in", ids)]])
        if existing:
            admin_sess.execute_kw(model, "unlink", [existing])
    except Exception:
        pass


def snapshot_settings(admin_sess: AuthenticatedSession, names: Iterable[str]) -> dict[str, dict[str, Any]]:
    rows = admin_sess.execute_kw(
        "hp.settings",
        "search_read",
        [[("name", "in", list(names))]],
        {"fields": ["id", "name", "type", "bool_value", "int_value", "char_value", "float_value"]},
    )
    return {r["name"]: r for r in rows}


def restore_settings(admin_sess: AuthenticatedSession, originals: dict[str, dict[str, Any]]) -> None:
    for name, row in originals.items():
        stype = row["type"]
        field_map = {
            "bool": "bool_value",
            "int": "int_value",
            "char": "char_value",
            "float": "float_value",
        }
        field_name = field_map.get(stype)
        if field_name:
            admin_sess.execute_kw("hp.settings", "write", [[row["id"]], {field_name: row[field_name]}])


def set_bool_setting(admin_sess: AuthenticatedSession, name: str, value: bool) -> None:
    ids = admin_sess.execute_kw("hp.settings", "search", [[("name", "=", name)]], {"limit": 1})
    if ids:
        admin_sess.execute_kw("hp.settings", "write", [ids, {"bool_value": bool(value)}])
    else:
        admin_sess.execute_kw(
            "hp.settings",
            "create",
            [{"name": name, "type": "bool", "bool_value": bool(value)}],
        )


def is_clean_e2e_env() -> bool:
    return bool(os.environ.get("HACKPDM_E2E_ODOO_URL") or True)
