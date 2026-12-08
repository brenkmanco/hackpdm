"""Shared fixtures, client lifecycle wrappers, and assertion helpers for E2E-M3."""

from __future__ import annotations

import atexit
import base64
from contextlib import contextmanager, suppress
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import sys
from typing import Any, Callable, Iterable, Iterator, Mapping, Sequence
import unittest
from urllib.parse import urlparse

from tests.e2e.harness.client_driver import (
    AutomationBridgeClient,
    AutomationCommandError,
    DesktopClientProcess,
    ResponsivenessMetrics,
    ShutdownMetrics,
    wait_until,
)
from tests.e2e.harness.config import E2EConfig
from tests.e2e.harness.docker_stack import EphemeralOdooStack
from tests.e2e.harness.odoo_rpc import AuthenticatedSession, OdooJsonRpcClient, b64_encode
from tests.e2e.harness.seed_e2e import (
    TINY_PNG_B64,
    SeededUser,
    SeededVault,
    approve_release_review,
    create_entry_with_version,
    safe_permanent_delete,
    safe_unlink,
    seed_vault,
    temporary_hp_settings,
    unique_name,
)

KITBOT_SUBDIR = Path("support_files") / "KitBot FRC 2026_SW2026"
KITBOT_SCREW_ASSY = (
    "am-1002 and am-1042 10-32 x 0500 and Nylock Nut Assembly_Square Configuration (19) _1__1.SLDASM"
)
KITBOT_SCREW_PARTS = (
    "10-32x0500_shcs_HX-SHCS 0.19-32x1.375x1-C-15_1.SLDPRT",
    "10-32 Nylock Nut 1_90631A411_1.SLDPRT",
    "10-32 Nylock Nut 1_90631A411-16_1.SLDPRT",
)


@dataclass
class E2EContext:
    """Process-scoped Odoo connection, ephemeral stack (if spawned locally), and SeededVault."""

    config: E2EConfig
    rpc_client: OdooJsonRpcClient
    admin: AuthenticatedSession
    vault: SeededVault
    odoo_host: str
    odoo_port: int
    stack: EphemeralOdooStack | None = None

    def user_for(self, role: str) -> SeededUser:
        return getattr(self.vault, role)

    def session_for(self, role: str) -> AuthenticatedSession:
        if role == "admin":
            return self.admin
        user = self.user_for(role)
        return self.rpc_client.authenticate(user.login, user.password)


_CONTEXT_CACHE: dict[tuple[str, str, str], E2EContext] = {}


def get_e2e_context() -> E2EContext:
    """Connect to the configured E2E Odoo stack (starting one if HACKPDM_E2E_ODOO_URL is unset)."""
    if "--skip-client-build" in sys.argv:
        os.environ.setdefault("HACKPDM_E2E_SKIP_CLIENT_BUILD", "1")
    config = E2EConfig.from_env_and_args()
    cache_key = (config.odoo_url, config.db_name, config.admin_login)
    if cache_key in _CONTEXT_CACHE:
        return _CONTEXT_CACHE[cache_key]

    stack: EphemeralOdooStack | None = None
    if not config.external_odoo:
        stack = EphemeralOdooStack(config)
        stack.start()
        atexit.register(stack.stop)

    parsed = urlparse(config.odoo_url)
    rpc_client = OdooJsonRpcClient(config.odoo_url, config.db_name, timeout=60.0)
    admin_sess = rpc_client.authenticate(config.admin_login, config.admin_password)
    ctx = E2EContext(
        config=config, rpc_client=rpc_client, admin=admin_sess, vault=seed_vault(admin_sess),
        odoo_host=parsed.hostname or "127.0.0.1", odoo_port=parsed.port or config.odoo_port, stack=stack,
    )
    _CONTEXT_CACHE[cache_key] = ctx
    return ctx


def sha1_of_bytes(data: bytes) -> str:
    return hashlib.sha1(data).hexdigest()


def sha1_of_file(path: Path) -> str:
    h = hashlib.sha1()
    with open(path, "rb") as fh:
        while chunk := fh.read(1024 * 1024):
            h.update(chunk)
    return h.hexdigest()


def _call_login(
    bridge: AutomationBridgeClient, ctx: E2EContext, proc: DesktopClientProcess, user: SeededUser,
    *, vault_dir: Path | None = None, timeout: float = 60.0, require_ok: bool = False, **overrides: Any,
) -> dict[str, Any]:
    target_vault = vault_dir or proc.vault_dir
    target_vault.mkdir(parents=True, exist_ok=True)
    params: dict[str, Any] = {
        "address": ctx.odoo_host, "port": str(ctx.odoo_port), "https": False, "database": ctx.config.db_name,
        "user": user.login, "password": user.password, "vault_path": str(target_vault),
        "dialogs": "auto_ok", **overrides,
    }
    if require_ok:
        params.setdefault("timeout_ms", int(timeout * 1000))
    res = bridge.call("session.login", params, timeout=timeout + 10.0)
    if require_ok and (not isinstance(res, dict) or res.get("loggedIn") is not True):
        raise AssertionError(f"session.login failed for {user.login}: {res!r}")
    return res


def create_isolated_server_folder(
    admin_sess: AuthenticatedSession, parent_dir_id: int, name_prefix: str
) -> tuple[int, str, str]:
    """Create a fresh hp.directory under parent_dir_id and return (id, name, tree_rel_path)."""
    folder_name = unique_name(name_prefix)
    dir_id = int(admin_sess.create("hp.directory", {"name": folder_name, "parent_id": parent_dir_id}))
    raw_complete = admin_sess.read_field("hp.directory", dir_id, "complete_name") or ""
    parts = [p.strip() for p in raw_complete.replace("\\", "/").strip("/").split("/") if p.strip()]
    return dir_id, folder_name, ("/".join(parts[1:]) if len(parts) > 1 else folder_name)


def seed_bulk_entries(
    admin_sess: AuthenticatedSession, dir_id: int, txt_type_id: int, count: int = 150, prefix: str = "item"
) -> list[int]:
    """Create ``count`` hp.entry + hp.version records in ``dir_id`` using batch RPC."""
    entry_ids = admin_sess.create(
        "hp.entry", [{"name": f"{prefix}_{i:04d}.txt", "dir_id": dir_id, "type_id": txt_type_id} for i in range(count)]
    )
    admin_sess.create("hp.version", [
        {
            "entry_id": eid, "dir_id": dir_id,
            "file_contents": b64_encode(f"bulk payload {idx:04d} {'x' * ((idx % 17) * 8)}\n".encode("ascii")),
        }
        for idx, eid in enumerate(entry_ids)
    ])
    return entry_ids


def copy_kitbot_screw_assembly(repo_root: Path, dest_dir: Path) -> tuple[Path, list[Path]]:
    """Copy KitBot ScrewAndNutsAssembly (.SLDASM + 3 .SLDPRT) into dest_dir."""
    src_root = repo_root / KITBOT_SUBDIR
    dest_dir.mkdir(parents=True, exist_ok=True)
    copied: list[Path] = []
    for name in (KITBOT_SCREW_ASSY, *KITBOT_SCREW_PARTS):
        src = src_root / name
        if not src.is_file():
            raise FileNotFoundError(f"Missing KitBot fixture: {src}")
        dst = dest_dir / name
        shutil.copy2(src, dst)
        copied.append(dst)
    return copied[0], copied[1:]


def make_large_payload_file(dest_dir: Path, filename: str = "large_payload.txt", size_bytes: int = 9_600_000) -> Path:
    """Create a deterministic >8 MiB file (exercising multi-chunk hp.upload & download)."""
    dest_dir.mkdir(parents=True, exist_ok=True)
    dst = dest_dir / filename
    pattern = b"HACKPDM_E2E_CHUNKED_8MIB_PAYLOAD_"
    block = (pattern * ((65536 // len(pattern)) + 1))[:65536]
    full_blocks, rem = divmod(size_bytes, len(block))
    with open(dst, "wb") as fh:
        for _ in range(full_blocks):
            fh.write(block)
        if rem:
            fh.write(block[:rem])
    return dst


def parse_vector4(raw: Any) -> tuple[int, int, int, int] | None:
    """Parse UiSettings Vector4<int> serialized as '(x, y, z, w)' or dict."""
    if isinstance(raw, dict):
        return (int(raw.get("x", 0)), int(raw.get("y", 0)), int(raw.get("z", 0)), int(raw.get("w", 0)))
    if isinstance(raw, str):
        m = re.match(r"^\s*\(?\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*\)?\s*$", raw)
        if m:
            return tuple(int(g) for g in m.groups())  # type: ignore[return-value]
    return None


class ClientE2ETestCase(unittest.TestCase):
    """Base TestCase providing shared E2EContext, client bridge helpers, and auto-cleaned server fixtures."""

    ctx: E2EContext
    client_proc: DesktopClientProcess
    bridge: AutomationBridgeClient

    @classmethod
    def setUpClass(cls) -> None:
        super().setUpClass()
        cls.ctx = get_e2e_context()

    def _b(self, bridge: AutomationBridgeClient | None) -> AutomationBridgeClient:
        return self.bridge if bridge is None else bridge

    def _p(self, proc: DesktopClientProcess | None) -> DesktopClientProcess:
        return self.client_proc if proc is None else proc

    def _user(self, role_or_user: str | SeededUser) -> SeededUser:
        return self.ctx.user_for(role_or_user) if isinstance(role_or_user, str) else role_or_user

    @contextmanager
    def spawn_client(
        self, *, role: str | None = None, no_destructive: bool = False, read_only: bool = False,
        deny: str | None = None, extra_env: Mapping[str, str] | None = None, isolated_home: Path | None = None,
        timeout: float = 45.0, stop_timeout: float = 10.0, auto_initialize: bool = True,
    ) -> Iterator[tuple[DesktopClientProcess, AutomationBridgeClient]]:
        proc_kwargs = {
            "isolated_home": isolated_home, "no_destructive": no_destructive,
            "read_only": read_only, "deny": deny, "extra_env": extra_env,
        }
        proc = DesktopClientProcess(self.ctx.config, **proc_kwargs)
        try:
            for attempt in range(2):
                try:
                    bridge = proc.start(timeout=timeout, auto_initialize=auto_initialize)
                    break
                except ConnectionRefusedError:
                    if attempt == 1 or proc._proc is None or proc._proc.poll() is not None:
                        raise
                    proc.stop(timeout=stop_timeout)
                    proc = DesktopClientProcess(self.ctx.config, **proc_kwargs)
            if auto_initialize and role is not None:
                _call_login(bridge, self.ctx, proc, self.ctx.user_for(role), timeout=90.0, require_ok=True)
            yield proc, bridge
        finally:
            proc.stop(timeout=stop_timeout)

    def attempt_login(
        self, role_or_user: str | SeededUser = "engineer", *,
        bridge: AutomationBridgeClient | None = None, proc: DesktopClientProcess | None = None, **kwargs: Any,
    ) -> dict[str, Any]:
        return _call_login(self._b(bridge), self.ctx, self._p(proc), self._user(role_or_user), **kwargs)

    def login_as(
        self, role_or_user: str | SeededUser = "engineer", *,
        bridge: AutomationBridgeClient | None = None, proc: DesktopClientProcess | None = None,
        vault_dir: Path | None = None, timeout: float = 90.0,
    ) -> dict[str, Any]:
        return _call_login(
            self._b(bridge), self.ctx, self._p(proc), self._user(role_or_user),
            vault_dir=vault_dir, timeout=timeout, require_ok=True,
        )

    def isolated_folder(self, prefix: str, parent_dir_id: int | None = None) -> tuple[int, str, list[int]]:
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id if parent_dir_id is None else parent_dir_id, prefix
        )
        tracked_eids: list[int] = []
        self.addCleanup(
            lambda: (
                safe_permanent_delete(self.ctx.admin, tracked_eids),
                safe_unlink(self.ctx.admin, "hp.directory", [dir_id]),
            )
        )
        return dir_id, rel_path, tracked_eids

    def _track_entry(self, eid: int, tracked_eids: list[int] | None) -> None:
        if tracked_eids is not None:
            tracked_eids.append(eid)
        else:
            self.addCleanup(safe_permanent_delete, self.ctx.admin, [eid])

    def seed_managed_entry(
        self, dir_id: int, name: str, content: bytes, *, type_key: str = "txt",
        tracked_eids: list[int] | None = None, preview_b64: str | None = None,
        child_version_ids: list[int] | None = None,
    ) -> tuple[int, int]:
        eid, vid = create_entry_with_version(
            self.ctx.admin, dir_id, name, self.ctx.vault.sample_types[type_key],
            content, preview_b64=preview_b64, child_version_ids=child_version_ids,
        )
        self._track_entry(eid, tracked_eids)
        return eid, vid

    def find_managed_entry(
        self, dir_id: int, name: str, *, tracked_eids: list[int] | None = None
    ) -> tuple[int, int]:
        entries = self.ctx.admin.search_read(
            "hp.entry", [("dir_id", "=", dir_id), ("name", "=", name)], fields=["id", "latest_version_id"]
        )
        self.assertEqual(len(entries), 1, f"Expected single hp.entry for {name!r} in dir {dir_id}: {entries!r}")
        eid = int(entries[0]["id"])
        latest = entries[0].get("latest_version_id")
        vid = int(latest[0]) if isinstance(latest, (list, tuple)) and latest else 0
        self._track_entry(eid, tracked_eids)
        return eid, vid

    def assert_records_absent(self, checks: Iterable[tuple[str, int]]) -> None:
        for model, rec_id in checks:
            self.assertEqual(self.ctx.admin.search(model, [("id", "=", rec_id)]), [])

    def wait_fm_idle(self, *, bridge: AutomationBridgeClient | None = None, timeout: float = 25.0) -> dict[str, Any]:
        b = self._b(bridge)

        def _done() -> dict[str, Any] | None:
            st = b.call("file_manager.state", {"rows": 5}, timeout=10.0)
            idle = st.get("IsTreeLoaded") and not st.get("IsTreeLoading") and not st.get("IsEntriesLoading")
            return st if idle else None

        return wait_until(_done, timeout=timeout, interval=0.15, desc="FileManager idle")

    def wait_graph_idle(self, *, bridge: AutomationBridgeClient | None = None, timeout: float = 20.0) -> bool:
        b = self._b(bridge)
        return bool(wait_until(
            lambda: b.vm_get("DependencyGraphViewModel", "IsGraphLoading", timeout=10.0) is False,
            timeout=timeout, interval=0.15, desc="DependencyGraph idle",
        ))

    def nav_wait_vm(
        self, page: str, vms: str | Sequence[str], *,
        bridge: AutomationBridgeClient | None = None, timeout: float = 10.0,
    ) -> None:
        b = self._b(bridge)
        b.call("nav.go", {"page": page})
        if isinstance(vms, str):
            b.wait_vm(vms, timeout=timeout)
        else:
            b.wait_vms(vms, timeout=timeout)

    def open_graph(
        self, entry_id: int, direction: str = "Children", *, bridge: AutomationBridgeClient | None = None
    ) -> None:
        b = self._b(bridge)
        self.nav_wait_vm("DependencyGraph", "DependencyGraphViewModel", bridge=b)
        b.vm_set("DependencyGraphViewModel", "Direction", direction)
        b.vm_call("DependencyGraphViewModel", "SetRoots", [[entry_id], False])
        self.wait_graph_idle(bridge=b, timeout=20.0)

    def select_theme(
        self, palette_key: str, form_key: str, *, save: bool = False, bridge: AutomationBridgeClient | None = None
    ) -> tuple[int, int]:
        b = self._b(bridge)
        self.nav_wait_vm("Settings", "ThemeEditorViewModel", bridge=b)
        palettes = b.vm_get("ThemeEditorViewModel", "PaletteTitles")["items"]
        forms = b.vm_get("ThemeEditorViewModel", "FormTitles")["items"]
        p_idx = next(i for i, t in enumerate(palettes) if palette_key in t.lower())
        f_idx = next(i for i, t in enumerate(forms) if form_key in t.lower())
        b.vm_set("ThemeEditorViewModel", "SelectedPaletteIndex", p_idx)
        b.vm_set("ThemeEditorViewModel", "SelectedFormIndex", f_idx)
        if save and b.vm_get("ThemeEditorViewModel", "HasUnsavedChanges"):
            b.vm_invoke("ThemeEditorViewModel", "Save", wait=True)
        return p_idx, f_idx

    def read_settings(self, proc: DesktopClientProcess | None = None) -> dict[str, Any]:
        return json.loads((self._p(proc).config_dir / "settings.json").read_text(encoding="utf-8"))

    def wait_settings(
        self, predicate: Callable[[dict[str, Any]], Any], *,
        proc: DesktopClientProcess | None = None, timeout: float = 5.0, desc: str = "settings.json update",
    ) -> Any:
        p = self._p(proc)
        return wait_until(
            lambda: predicate(self.read_settings(p)) if (p.config_dir / "settings.json").is_file() else None,
            timeout=timeout, desc=desc,
        )

    def read_log_tail(self, lines: int = 200, *, bridge: AutomationBridgeClient | None = None) -> str:
        return "\n".join(self._b(bridge).call("logs.tail", {"lines": lines}).get("lines") or [])

    def pdm_ok(
        self, cmd: str, params: dict[str, Any], *, bridge: AutomationBridgeClient | None = None, timeout: float = 30.0
    ) -> dict[str, Any]:
        res = self._b(bridge).call(cmd, params, timeout=timeout)
        self.assertIs(res.get("completedWithoutErrors"), True, f"{cmd} had errors: {res!r}")
        return res

    def wait_dialog_respond(
        self, result: str = "OK", *, bridge: AutomationBridgeClient | None = None,
        timeout: float = 10.0, desc: str = "dialog",
    ) -> dict[str, Any]:
        b = self._b(bridge)
        dlgs = wait_until(lambda: b.call("dialogs.list") or None, timeout=timeout, desc=desc)
        b.call("dialogs.respond", {"id": dlgs[0]["id"], "result": result})
        return dlgs[0]

    def submit_odoo_settings(
        self, updates: Iterable[tuple[str, Any]], *,
        wait: bool = False, dialogs: str = "show", bridge: AutomationBridgeClient | None = None,
    ) -> str | None:
        b = self._b(bridge)
        self.nav_wait_vm("Configuration", "OdooSettingsViewModel", bridge=b)
        orig_addr = b.call("config.get")["odoo"].get("OdooAddress")
        for prop, val in updates:
            b.vm_set("OdooSettingsViewModel", prop, val)
        b.vm_invoke("OdooSettingsViewModel", "Submit", wait=wait, dialogs=dialogs)
        return orig_addr

    def assert_non_admin_purge_rejected(self, entry_id: int, *, bridge: AutomationBridgeClient | None = None) -> None:
        res = self._b(bridge).call(
            "pdm.permanent_delete", {"entry_ids": [entry_id]}, raise_on_failure=False, timeout=30.0
        )
        if res.get("ok"):
            self.assertIs((res.get("value") or {}).get("deleted"), False)

    def admin_purge_and_verify(
        self, entry_id: int, absent_checks: Iterable[tuple[str, int]], *,
        login: bool = True, bridge: AutomationBridgeClient | None = None, proc: DesktopClientProcess | None = None,
    ) -> dict[str, Any]:
        b = self._b(bridge)
        if login:
            self.login_as("pdm_admin", bridge=b, proc=self._p(proc))
        res = b.call("pdm.permanent_delete", {"entry_ids": [entry_id]}, timeout=30.0)
        self.assertIs(res.get("deleted"), True)
        self.assert_records_absent(absent_checks)
        return res

    def _assert_file_mode(self, path: Path, mask: int, expect_zero: bool, label: str) -> None:
        self.assertTrue(path.is_file(), f"Expected file to exist: {path}")
        mode = stat.S_IMODE(path.stat().st_mode)
        (self.assertEqual if expect_zero else self.assertNotEqual)(
            mode & mask, 0, f"Expected {label} permissions on {path}, got mode {oct(mode)}"
        )

    def assert_read_only(self, path: Path) -> None:
        self._assert_file_mode(path, 0o222, True, "read-only")

    def assert_writable(self, path: Path) -> None:
        self._assert_file_mode(path, stat.S_IWUSR, False, "user-writable")

    def assert_cmd_error(
        self, fn: Callable[[], Any], expected_codes: str | tuple[str, ...] | list[str]
    ) -> AutomationCommandError:
        codes = (expected_codes,) if isinstance(expected_codes, str) else tuple(expected_codes)
        try:
            res = fn()
        except AutomationCommandError as exc:
            self.assertIn(exc.code, codes, f"Expected command error code in {codes!r}, got {exc.code!r}: {exc.message}")
            return exc
        self.fail(f"Expected AutomationCommandError in {codes!r}, but succeeded with {res!r}.")
        raise AssertionError("unreachable")

    def assert_cmds_error(
        self, calls: Iterable[tuple[str, dict[str, Any] | None]],
        expected_codes: str | tuple[str, ...] | list[str], *, bridge: AutomationBridgeClient | None = None,
    ) -> None:
        b = self._b(bridge)
        for cmd, params in calls:
            self.assert_cmd_error(lambda c=cmd, p=params: b.call(c, p), expected_codes)

    def assert_clean_shutdown(self, metrics: ShutdownMetrics, max_ms: float | None = 10000.0) -> None:
        self.assertFalse(metrics.timed_out, f"Shutdown timed out: {metrics}")
        self.assertTrue(metrics.clean_exit, f"Unclean shutdown: {metrics}")
        if max_ms is not None:
            self.assertLess(metrics.elapsed_ms, max_ms)
        self.assertTrue(metrics.discovery_cleaned, f"Discovery file not cleaned: {metrics}")

    def assert_secrets_redacted(
        self, secret: str, *, bridge: AutomationBridgeClient | None = None, lines: int = 300
    ) -> None:
        b = self._b(bridge)
        self.assertNotIn(secret, str(b.call("session.status")))
        self.assertNotIn(secret, str(b.call("config.get")))
        self.assertNotIn(secret, self.read_log_tail(lines=lines, bridge=b))

    def assert_png_screenshot(
        self, shot: dict[str, Any], shot_path: Path, *,
        check_mime: bool = False, check_dimensions: bool = True, verify_b64_exact: bool = False,
    ) -> None:
        if check_mime:
            self.assertEqual(shot.get("mimeType"), "image/png")
        if check_dimensions:
            self.assertGreater(shot.get("width", 0), 0)
            self.assertGreater(shot.get("height", 0), 0)
        self.assertTrue(shot_path.is_file())
        raw = shot_path.read_bytes()
        self.assertTrue(raw.startswith(b"\x89PNG\r\n\x1a\n"))
        self.assertEqual(shot.get("bytes"), len(raw))
        b64_val = shot.get("base64") or ""
        self.assertTrue(b64_val.startswith("iVBORw0KGgo"))
        if verify_b64_exact and len(b64_val) <= 65536:
            self.assertEqual(base64.b64decode(b64_val), raw)

    def run_responsive(
        self, workload: Callable[[], Any], *, bridge: AutomationBridgeClient | None = None,
        desc: str = "workload", check_errors: bool = False,
    ) -> tuple[Any, ResponsivenessMetrics]:
        result, metrics = self._b(bridge).measure_ui_responsiveness(workload)
        if check_errors:
            self.assertEqual(metrics.error_count, 0)
        self.assertEqual(
            metrics.stalled_probes, 0, f"UI stalled during {desc}: max={metrics.max_latency_ms:.1f}ms ({metrics})"
        )
        return result, metrics


class SharedClientTestCase(ClientE2ETestCase):
    """Class-scoped DesktopClientProcess sharing to keep E2E execution fast without state leaks."""

    LOGIN_ROLE: str | None = "engineer"
    NO_DESTRUCTIVE: bool = False
    READ_ONLY: bool = False
    DENY: str | None = None
    RESET_PANELS: bool = False

    shutdown_metrics: ShutdownMetrics | None = None

    @classmethod
    def setUpClass(cls) -> None:
        super().setUpClass()
        cls.client_proc = DesktopClientProcess(
            cls.ctx.config, no_destructive=cls.NO_DESTRUCTIVE, read_only=cls.READ_ONLY, deny=cls.DENY
        )
        try:
            cls.bridge = cls.client_proc.start(timeout=45.0, auto_initialize=True)
            if cls.LOGIN_ROLE is not None:
                _call_login(
                    cls.bridge, cls.ctx, cls.client_proc, cls.ctx.user_for(cls.LOGIN_ROLE),
                    timeout=90.0, require_ok=True,
                )
        except Exception:
            cls.client_proc.stop(timeout=10.0)
            raise

    @classmethod
    def tearDownClass(cls) -> None:
        try:
            if getattr(cls, "client_proc", None) is not None:
                cls.shutdown_metrics = cls.client_proc.stop(timeout=10.0)
        finally:
            super().tearDownClass()

    def setUp(self) -> None:
        super().setUp()
        if self.LOGIN_ROLE is not None:
            self.ensure_logged_in(self.LOGIN_ROLE)
        self.close_open_dialogs_best_effort()
        if self.RESET_PANELS:
            for panel in ("panels.status", "panels.search"):
                self.bridge.call(panel, {"action": "close"}, raise_on_failure=False)

    def ensure_logged_in(self, role: str | None = None) -> dict[str, Any]:
        user = self.ctx.user_for(role or self.LOGIN_ROLE or "engineer")
        status = self.bridge.call("session.status")
        if status.get("loggedIn") and status.get("account") == user.login:
            return status
        self.login_as(user)
        return self.bridge.call("session.status")

    def close_open_dialogs_best_effort(self) -> None:
        with suppress(Exception):
            for dlg in reversed(self.bridge.call("dialogs.list", timeout=5.0) or []):
                results = dlg.get("results") or []
                choice = "Cancel" if "Cancel" in results else (results[0] if results else "OK")
                self.bridge.call(
                    "dialogs.respond", {"id": dlg["id"], "result": choice}, raise_on_failure=False, timeout=5.0
                )


find_x11_window = DesktopClientProcess.find_x11_window
resize_x11_window = DesktopClientProcess.resize_x11_window
get_x11_window_props = DesktopClientProcess.get_x11_window_props
