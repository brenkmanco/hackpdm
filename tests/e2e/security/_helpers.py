"""Shared fixtures, helpers, base test case, and strict fault assertions for E2E security tests."""

from __future__ import annotations

import base64
from dataclasses import dataclass
import hashlib
import struct
from typing import Any, Callable, Iterable, Sequence
import unittest

from tests.e2e.harness.config import E2EConfig
from tests.e2e.harness.odoo_rpc import AuthenticatedSession, OdooJsonRpcClient, OdooRpcFault, b64_encode
from tests.e2e.harness.seed_e2e import (
    TINY_PNG_B64,
    SeededVault,
    create_entry_with_version,
    ensure_hp_setting,
    restore_hp_settings,
    safe_permanent_delete,
    safe_unlink,
    seed_vault,
    snapshot_hp_settings,
    unique_name,
)

MAX_CHUNK_BYTES = 8 * 1024 * 1024
_MASKED_SECRET_VALUES = ("", False, None, "********")
_SECURITY_GROUP_XML_IDS = (
    ("hackpdm", "group_pdm_viewer"), ("hackpdm", "group_pdm_user"), ("hackpdm", "group_pdm_admin"),
    ("base", "group_system"), ("base", "group_portal"), ("base", "group_user"),
)


def _make_1x1_bmp() -> bytes:
    file_hdr = struct.pack("<2sIHHI", b"BM", 58, 0, 0, 54)
    dib_hdr = struct.pack("<IIIHHIIIIII", 40, 1, 1, 1, 24, 0, 4, 2835, 2835, 0, 0)
    return file_hdr + dib_hdr + b"\x00\x00\xff\x00"


# Valid 1x1 images across all 5 supported preview formats (Pillow-verified).
TINY_BMP_BYTES = _make_1x1_bmp()
TINY_BMP_B64 = b64_encode(TINY_BMP_BYTES)
TINY_GIF_B64 = "R0lGODdhAQABAIcAAP8" + ("A" * 1042) + "CwAAAAAAQABAAAIBAABBAQAOw=="
TINY_GIF_BYTES = base64.b64decode(TINY_GIF_B64)
TINY_JPEG_B64 = (
    "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0"
    "Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIy"
    "MjL/wAARCAABAAEDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQID"
    "AAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlq"
    "c3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3"
    "+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEI"
    "FEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImK"
    "kpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDi"
    "6KKK+ZP3E//Z"
)
TINY_JPEG_BYTES = base64.b64decode(TINY_JPEG_B64)
TINY_WEBP_B64 = (
    "UklGRj4AAABXRUJQVlA4IDIAAABQAQCdASoBAAEAAUAmJaAABHQAAP7yqX//+bA/9vP/BHoB///S4P/+lwf/9Lg/9KQAAA=="
)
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
        return getattr(self, role)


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
    role_sessions = {
        role: client.authenticate(getattr(vault, role).login, getattr(vault, role).password)
        for role in ("viewer", "engineer", "engineer2", "pdm_admin", "sys_admin")
    }
    group_ids = {
        f"{mod}.{xml}": res_id
        for mod, xml in _SECURITY_GROUP_XML_IDS
        if (res_id := admin_sess.lookup_xml_id(mod, xml, required=False)) is not None
    }
    ctx = SecurityContext(
        config=config, client=client, vault=vault, admin=admin_sess, group_ids=group_ids, **role_sessions
    )
    _CTX_CACHE[cache_key] = ctx
    return ctx


def assert_rpc_fault(
    testcase: unittest.TestCase, fn: Callable[[], Any],
    expected_names: Iterable[str] | str | None = None, msg_substr: str | None = None,
) -> OdooRpcFault:
    """Execute ``fn()`` and assert it raises ``OdooRpcFault`` matching expected class/substring."""
    try:
        result = fn()
    except OdooRpcFault as exc:
        if expected_names is not None:
            names = [expected_names] if isinstance(expected_names, str) else list(expected_names)
            actual = exc.exception_name or ""
            if not any(actual == exp or actual.endswith(f".{exp}") or exp in actual for exp in names):
                testcase.fail(
                    f"Expected OdooRpcFault in {names!r}, got exception_name={actual!r} "
                    f"(message={exc.exception_message or exc.message!r})."
                )
        if msg_substr is not None:
            haystack = " ".join(p for p in (exc.exception_name, exc.exception_message, exc.message) if p).lower()
            if msg_substr.lower() not in haystack:
                testcase.fail(f"Expected {msg_substr!r} in OdooRpcFault details, got: {haystack!r}")
        return exc
    except Exception as exc:  # pragma: no cover - surfaced cleanly as failure if non-fault
        testcase.fail(f"Expected OdooRpcFault, got {type(exc).__name__}: {exc}")
        raise
    testcase.fail(f"Expected OdooRpcFault, but RPC succeeded with {result!r}.")
    raise AssertionError("unreachable")


def set_bool_setting(admin_sess: AuthenticatedSession, name: str, value: bool) -> None:
    ensure_hp_setting(admin_sess, name, "bool", bool(value), field_name="bool_value")


def _collect_leaf_values(obj: Any):
    if isinstance(obj, list):
        for item in obj:
            yield from _collect_leaf_values(item)
    elif isinstance(obj, dict) and "value" in obj:
        yield obj["value"]


class SecurityTestCase(unittest.TestCase):
    """Base TestCase providing auto-cleanup vault builders, RPC wrappers, and declarative fault assertions."""

    ctx: SecurityContext
    client: OdooJsonRpcClient
    vault: SeededVault
    admin: AuthenticatedSession
    viewer: AuthenticatedSession
    engineer: AuthenticatedSession
    engineer2: AuthenticatedSession
    pdm_admin: AuthenticatedSession
    sys_admin: AuthenticatedSession

    @classmethod
    def setUpClass(cls) -> None:
        cls.ctx = get_security_context()
        cls.client = cls.ctx.client
        cls.vault = cls.ctx.vault
        cls.admin = cls.ctx.admin
        cls.viewer = cls.ctx.viewer
        cls.engineer = cls.ctx.engineer
        cls.engineer2 = cls.ctx.engineer2
        cls.pdm_admin = cls.ctx.pdm_admin
        cls.sys_admin = cls.ctx.sys_admin

    def create_managed(self, sess: AuthenticatedSession, model: str, vals: dict[str, Any]) -> int:
        rec_id = int(sess.create(model, vals))
        self.addCleanup(safe_unlink, self.admin, model, [rec_id])
        return rec_id

    def scratch_dir(
        self, sess: AuthenticatedSession | None = None, parent_id: int | None = None,
        prefix: str = "sec_dir", deleted: bool = False,
    ) -> int:
        vals: dict[str, Any] = {
            "name": unique_name(prefix),
            "parent_id": self.vault.sub_dir_id if parent_id is None else parent_id,
        }
        if deleted:
            vals["deleted"] = True
        return self.create_managed(sess or self.engineer, "hp.directory", vals)

    def make_entry(
        self, sess: AuthenticatedSession, dir_id: int, prefix: str = "sec_part", ext: str | None = None,
        type_key: str = "txt", *, name: str | None = None, content: bytes = b"hackpdm e2e security payload\n",
        preview_b64: str | None = None, with_version: bool = True,
    ) -> Any:
        fname = name or unique_name(prefix, f".{type_key}" if ext is None else ext)
        type_id = self.vault.sample_types[type_key]
        if with_version:
            eid, vid = create_entry_with_version(
                sess, dir_id, fname, type_id, content=content, preview_b64=preview_b64
            )
            self.addCleanup(safe_permanent_delete, self.admin, [eid])
            return eid, vid
        eid = int(sess.create("hp.entry", {"name": fname, "dir_id": dir_id, "type_id": type_id}))
        self.addCleanup(safe_permanent_delete, self.admin, [eid])
        return eid

    def find_managed_entry(self, dir_id: int, name: str) -> int:
        found = self.admin.search("hp.entry", [("dir_id", "=", dir_id), ("name", "=", name)])
        self.assertEqual(len(found), 1, f"Expected single hp.entry {name!r} in dir {dir_id}, got {found!r}")
        eid = int(found[0])
        self.addCleanup(safe_permanent_delete, self.admin, [eid])
        return eid

    def latest_version_id(self, entry_id: int) -> int:
        return int(self.admin.read_m2o_id("hp.entry", entry_id, "latest_version_id"))

    def create_commit(
        self, sess: AuthenticatedSession | None = None, prefix: str = "sec_commit", *, with_node: bool = True
    ) -> int:
        vals: dict[str, Any] = {"name": unique_name(prefix)}
        if with_node:
            vals["node_by"] = self.vault.sample_node_id
        return self.create_managed(sess or self.engineer, "hp.pdm.commit", vals)

    def stage_row(
        self, sess: AuthenticatedSession, commit_id: int, target_model: str, payload: dict[str, Any],
        *, with_commit_id: bool = True, cleanup: bool = False,
    ) -> int:
        vals: dict[str, Any] = {"committing_id": commit_id, "target_model": target_model, "payload": payload}
        if with_commit_id:
            vals["commit_id"] = commit_id
        if cleanup:
            return self.create_managed(sess, "hp.record.staged", vals)
        return int(sess.create("hp.record.staged", vals))

    def stage_entry_and_version(
        self, sess: AuthenticatedSession, commit_id: int, dir_id: int, name: str, type_key: str = "txt",
        *, content: bytes | None = None, upload_id: int | None = None,
        entry_extra: dict[str, Any] | None = None, version_extra: dict[str, Any] | None = None,
        cleanup_staged: bool = False,
    ) -> tuple[int, int]:
        entry_payload = {
            "name": name, "dir_id": dir_id, "type_id": self.vault.sample_types[type_key], **(entry_extra or {})
        }
        s_entry = self.stage_row(sess, commit_id, "hp.entry", entry_payload, cleanup=cleanup_staged)
        ver_payload: dict[str, Any] = {"entry_id": s_entry, "dir_id": dir_id, **(version_extra or {})}
        if upload_id is not None:
            ver_payload["upload_id"] = upload_id
        elif content is not None:
            ver_payload["file_contents"] = b64_encode(content)
        return s_entry, self.stage_row(sess, commit_id, "hp.version", ver_payload, cleanup=cleanup_staged)

    def start_commit(self, sess: AuthenticatedSession, commit_id: int) -> dict[str, Any]:
        return sess.execute_kw("hp.pdm.commit", "start_commit", [[commit_id]])[0]

    def stage_and_commit_managed(
        self, sess: AuthenticatedSession, rows: list[tuple[str, dict[str, Any]]], name: str | None = None
    ) -> tuple[int, list[int], dict[str, Any]]:
        cid = self.create_managed(
            sess, "hp.pdm.commit", {"name": name or unique_name("sec_commit"), "node_by": self.vault.sample_node_id}
        )
        staged_ids = [self.stage_row(sess, cid, model, payload) for model, payload in rows]
        return cid, staged_ids, self.start_commit(sess, cid)

    def stage_and_commit_entry_version(
        self, sess: AuthenticatedSession, dir_id: int, name: str, *, type_key: str = "txt",
        content: bytes | None = None, upload_id: int | None = None,
        commit_prefix: str = "c_ev", extra_rows: tuple[tuple[str, dict], ...] = (),
    ) -> dict[str, Any]:
        cid = self.create_commit(sess, prefix=commit_prefix)
        self.stage_entry_and_version(sess, cid, dir_id, name, type_key=type_key, content=content, upload_id=upload_id)
        for model, payload in extra_rows:
            self.stage_row(sess, cid, model, payload)
        return self.start_commit(sess, cid)

    def commit_existing_version(
        self, sess: AuthenticatedSession, entry_id: int,
        *, dir_id: int | None = None, content: bytes | None = None, upload_id: int | None = None,
    ) -> dict[str, Any]:
        payload: dict[str, Any] = {"__internal__existing": True, "entry_id": entry_id}
        if dir_id is not None:
            payload["dir_id"] = dir_id
        if upload_id is not None:
            payload["upload_id"] = upload_id
        if content is not None:
            payload["file_contents"] = b64_encode(content)
        return self.stage_and_commit_managed(sess, [("hp.version", payload)])[2]

    def assert_commit_result(
        self, res: dict[str, Any], *, committed: bool = True, err_substr: str | None = None
    ) -> None:
        if committed:
            self.assertTrue(res["committed"], res.get("message_exception"))
            self.assertFalse(res["errored"])
        else:
            self.assertFalse(res["committed"])
            self.assertTrue(res["errored"])
        if err_substr is not None:
            self.assertIn(err_substr, res["message_exception"])

    def upload_managed(self, sess: AuthenticatedSession, data: bytes, chunk_size: int = MAX_CHUNK_BYTES) -> int:
        uid = self.begin_upload_managed(sess, len(data), hashlib.sha1(data).hexdigest())
        offset = 0
        while offset < len(data):
            chunk_b64 = b64_encode(data[offset : offset + chunk_size])
            offset = int(sess.execute_kw("hp.upload", "upload_chunk", [uid, offset, chunk_b64]))
        ok = sess.execute_kw("hp.upload", "upload_finish", [uid])
        if ok is not True:
            raise AssertionError(f"upload_finish failed for upload {uid}: {ok!r}")
        return uid

    def begin_upload_managed(self, sess: AuthenticatedSession, size: int, sha1: str) -> int:
        uid = int(sess.execute_kw("hp.upload", "upload_begin", [size, sha1])["id"])
        self.addCleanup(safe_unlink, self.admin, "hp.upload", [uid])
        return uid

    def create_review(
        self, sess: AuthenticatedSession, version_id: int, user_id: int | None = None, **extra: Any
    ) -> int:
        vals = {
            "review_release_version_id": version_id,
            "review_user_id": self.vault.engineer.uid if user_id is None else user_id,
            **extra,
        }
        return self.create_managed(sess, "hp.release.review", vals)

    def decide_review(self, sess: AuthenticatedSession, rev_id: int, accepted: bool, note: str = "") -> dict[str, Any]:
        return sess.execute_kw("hp.release.review", "reviewer_decision", [rev_id, accepted, note])

    def approve_review(
        self, sess: AuthenticatedSession, version_id: int, note: str = "approved", **extra: Any
    ) -> tuple[int, int]:
        rev_id = self.create_review(sess, version_id, **extra)
        return rev_id, int(self.decide_review(sess, rev_id, True, note)["release_id"])

    def manage_settings(self, names: Sequence[str], **bool_overrides: bool) -> None:
        self.addCleanup(restore_hp_settings, self.admin, snapshot_hp_settings(self.admin, names))
        for key, val in bool_overrides.items():
            set_bool_setting(self.admin, key, val)

    def set_children(self, sess: AuthenticatedSession, version_id: int, child_vids: Sequence[int]) -> None:
        sess.write("hp.version", version_id, {"child_ids": [(6, 0, list(child_vids))]})

    def checkout(self, sess: AuthenticatedSession, version_id: int) -> Any:
        return sess.execute_kw("hp.version", "checkout_entry", [version_id, self.vault.sample_node_id])

    def get_entries(self, sess: AuthenticatedSession, dir_id: int, with_deleted: bool = False) -> dict[str, Any]:
        return sess.execute_kw("hp.directory", "get_entries", [[dir_id, with_deleted]])

    def get_dir_tree(self, sess: AuthenticatedSession, dir_id: int, with_entries: bool = True) -> dict[str, Any]:
        return sess.execute_kw("hp.directory", "get_children_directories_by_id", [dir_id, with_entries])

    def get_all_entry_ids(
        self, sess: AuthenticatedSession, dir_id: int, with_deleted: bool = False, with_sub: bool = True
    ) -> list[int]:
        return sess.execute_kw("hp.directory", "get_all_entry_ids", [dir_id, with_deleted, with_sub])

    def last_available_dir(self, sess: AuthenticatedSession, paths: list[Any]) -> dict[str, Any]:
        return sess.execute_kw("hp.directory", "last_available_directory", [paths])

    def dep_entries(self, sess: AuthenticatedSession, version_id: int) -> set[int]:
        return set(sess.execute_kw("hp.version", "get_recursive_dependency_entries", [[version_id]]))

    def dep_versions(self, sess: AuthenticatedSession, version_id: int) -> set[int]:
        return set(sess.execute_kw("hp.version", "get_recursive_dependency_versions", [[version_id]]))

    def dep_entries_by_entries(self, sess: AuthenticatedSession, entry_id: int) -> set[int]:
        return set(sess.execute_kw("hp.version", "get_recursive_dependency_entries_by_entries", [[entry_id]]))

    def read_contents(
        self, sess: AuthenticatedSession, vid: int, offset: int = 0, length: int = MAX_CHUNK_BYTES
    ) -> dict[str, Any]:
        return sess.execute_kw("hp.version", "read_contents", [vid, offset, length])

    def read_all_contents(
        self, sess: AuthenticatedSession, vid: int, chunk_size: int = MAX_CHUNK_BYTES
    ) -> tuple[bytes, str]:
        buf = bytearray()
        offset = 0
        expected_sha = ""
        while True:
            piece = self.read_contents(sess, vid, offset, chunk_size)
            expected_sha = piece["checksum"]
            raw = base64.b64decode(piece["data"])
            if not raw:
                break
            buf.extend(raw)
            offset += len(raw)
            if offset >= piece["size"]:
                break
        return bytes(buf), expected_sha

    def perm_delete(self, sess: AuthenticatedSession, entry_ids: Sequence[int]) -> Any:
        return sess.execute_kw("hp.entry", "permanent_delete", [list(entry_ids)])

    def assert_fault(
        self, fn: Callable[[], Any], expected: Iterable[str] | str | None = None, msg_substr: str | None = None
    ) -> OdooRpcFault:
        return assert_rpc_fault(self, fn, expected_names=expected, msg_substr=msg_substr)

    def assert_rpc_denied(
        self, sess: AuthenticatedSession, model: str, method: str, args: Sequence[Any] = (),
        kwargs: dict[str, Any] | None = None, *,
        expected: Iterable[str] | str | None = "AccessError", msg_substr: str | None = None,
    ) -> OdooRpcFault:
        return assert_rpc_fault(
            self, lambda: sess.execute_kw(model, method, list(args), kwargs),
            expected_names=expected, msg_substr=msg_substr,
        )

    def assert_all_rpc_denied(
        self, probes: Iterable[tuple[Any, ...]], *,
        expected: Iterable[str] | str | None = "AccessError", msg_substr: str | None = None,
    ) -> None:
        for probe in probes:
            sess, model, method, args = probe[:4]
            kwargs = probe[4] if len(probe) > 4 else None
            self.assert_rpc_denied(sess, model, method, args, kwargs, expected=expected, msg_substr=msg_substr)

    def assert_calls_denied(
        self, sess: AuthenticatedSession, calls: Iterable[tuple[Any, ...]], *,
        expected: Iterable[str] | str | None = "AccessError", msg_substr: str | None = None,
    ) -> None:
        for call in calls:
            model, method, args = call[:3]
            kwargs = call[3] if len(call) > 3 else None
            self.assert_rpc_denied(sess, model, method, args, kwargs, expected=expected, msg_substr=msg_substr)

    def assert_args_denied(
        self, sess: AuthenticatedSession, model: str, method: str, arg_lists: Iterable[Sequence[Any]], *,
        expected: Iterable[str] | str | None = "UserError", msg_substr: str | None = None,
    ) -> None:
        for args in arg_lists:
            self.assert_rpc_denied(sess, model, method, args, expected=expected, msg_substr=msg_substr)

    def assert_writes_denied(
        self, sess: AuthenticatedSession, model: str, rec_id: int, vals_list: Iterable[dict[str, Any]], *,
        expected: Iterable[str] | str | None = "AccessError",
    ) -> None:
        self.assert_args_denied(sess, model, "write", ([[rec_id], vals] for vals in vals_list), expected=expected)

    def assert_creates_denied(
        self, sess: AuthenticatedSession, model: str, vals_list: Iterable[dict[str, Any]], *,
        expected: Iterable[str] | str | None = "AccessError",
    ) -> None:
        self.assert_args_denied(sess, model, "create", ([vals] for vals in vals_list), expected=expected)

    def assert_fields(self, mapping: dict[str, Any], expected: dict[str, Any]) -> None:
        for key, val in expected.items():
            self.assertEqual(mapping[key], val, key)

    def assert_falsy_fields(self, mapping: dict[str, Any], *keys: str) -> None:
        for key in keys:
            self.assertFalse(mapping[key], key)

    def assert_records_absent(self, checks: Iterable[tuple[str, int | Sequence[int]]]) -> None:
        for model, rec_ids in checks:
            domain = [("id", "=", rec_ids)] if isinstance(rec_ids, int) else [("id", "in", list(rec_ids))]
            self.assertEqual(self.admin.search(model, domain), [])

    def assert_no_password_leak(self, sess: AuthenticatedSession, entry_id: int, paths: Sequence[str]) -> None:
        for secret_path in paths:
            try:
                rows = sess.execute_kw("hp.entry", "smart_read", [None, [entry_id], [secret_path]])
            except OdooRpcFault as exc:
                self.assertIn("AccessError", exc.exception_name or "", f"Unexpected fault on {secret_path!r}: {exc}")
                continue
            for row in rows:
                for val in _collect_leaf_values(row.get(secret_path)):
                    self.assertIn(
                        val, _MASKED_SECRET_VALUES, f"Password leaked on {secret_path!r} by {sess.login}: {val!r}"
                    )
