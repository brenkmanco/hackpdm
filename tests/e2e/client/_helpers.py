"""Shared fixtures, client lifecycle wrappers, and assertion helpers for E2E-M3."""

from __future__ import annotations

import atexit
import base64
from contextlib import contextmanager
from dataclasses import dataclass
import hashlib
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import subprocess
import sys
import time
from typing import Any, Callable, Iterator, Mapping
import unittest
from urllib.parse import urlparse
from uuid import uuid4
import zlib

from tests.e2e.harness.client_driver import (
    AutomationBridgeClient,
    AutomationCommandError,
    DesktopClientProcess,
    ShutdownMetrics,
)
from tests.e2e.harness.config import E2EConfig
from tests.e2e.harness.docker_stack import EphemeralOdooStack
from tests.e2e.harness.odoo_rpc import AuthenticatedSession, OdooJsonRpcClient
from tests.e2e.harness.seed_e2e import SeededUser, SeededVault, seed_vault


def _make_1x1_png() -> bytes:
    def _chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0)
    idat = zlib.compress(b"\x00\xff\x00\x00")
    return b"\x89PNG\r\n\x1a\n" + _chunk(b"IHDR", ihdr) + _chunk(b"IDAT", idat) + _chunk(b"IEND", b"")


TINY_PNG_BYTES = _make_1x1_png()
TINY_PNG_B64 = base64.b64encode(TINY_PNG_BYTES).decode("ascii")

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
        mapping = {
            "viewer": self.vault.viewer,
            "engineer": self.vault.engineer,
            "engineer2": self.vault.engineer2,
            "pdm_admin": self.vault.pdm_admin,
            "sys_admin": self.vault.sys_admin,
        }
        return mapping[role]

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
    host = parsed.hostname or "127.0.0.1"
    port = parsed.port or config.odoo_port

    rpc_client = OdooJsonRpcClient(config.odoo_url, config.db_name, timeout=60.0)
    admin_sess = rpc_client.authenticate(config.admin_login, config.admin_password)
    vault = seed_vault(admin_sess)

    ctx = E2EContext(
        config=config,
        rpc_client=rpc_client,
        admin=admin_sess,
        vault=vault,
        odoo_host=host,
        odoo_port=port,
        stack=stack,
    )
    _CONTEXT_CACHE[cache_key] = ctx
    return ctx


def unique_name(prefix: str, ext: str = "") -> str:
    return f"{prefix}_{uuid4().hex[:8]}{ext}"


def sha1_of_bytes(data: bytes) -> str:
    return hashlib.sha1(data).hexdigest()


def sha1_of_file(path: Path) -> str:
    h = hashlib.sha1()
    with open(path, "rb") as fh:
        while True:
            chunk = fh.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def wait_until(
    predicate: Callable[[], Any],
    timeout: float = 15.0,
    interval: float = 0.15,
    desc: str = "condition",
) -> Any:
    deadline = time.monotonic() + timeout
    last_exc: Exception | None = None
    while time.monotonic() < deadline:
        try:
            val = predicate()
            if val:
                return val
        except Exception as exc:
            last_exc = exc
        time.sleep(interval)
    if last_exc is not None:
        raise TimeoutError(f"Timed out after {timeout:.1f}s waiting for {desc}; last error: {last_exc}")
    raise TimeoutError(f"Timed out after {timeout:.1f}s waiting for {desc}.")


def login_bridge(
    bridge: AutomationBridgeClient,
    ctx: E2EContext,
    client_proc: DesktopClientProcess,
    user: SeededUser,
    vault_dir: Path | None = None,
    timeout: float = 90.0,
) -> dict[str, Any]:
    target_vault = vault_dir or client_proc.vault_dir
    target_vault.mkdir(parents=True, exist_ok=True)
    res = bridge.call(
        "session.login",
        {
            "address": ctx.odoo_host,
            "port": str(ctx.odoo_port),
            "https": False,
            "database": ctx.config.db_name,
            "user": user.login,
            "password": user.password,
            "vault_path": str(target_vault),
            "timeout_ms": int(timeout * 1000),
            "dialogs": "auto_ok",
        },
        timeout=timeout + 10.0,
    )
    if not isinstance(res, dict) or res.get("loggedIn") is not True:
        raise AssertionError(f"session.login failed for {user.login}: {res!r}")
    return res


@contextmanager
def spawn_client(
    ctx: E2EContext,
    *,
    no_destructive: bool = False,
    read_only: bool = False,
    deny: str | None = None,
    extra_env: Mapping[str, str] | None = None,
    isolated_home: Path | None = None,
    auto_login_user: SeededUser | None = None,
    timeout: float = 45.0,
    stop_timeout: float = 10.0,
    auto_initialize: bool = True,
) -> Iterator[tuple[DesktopClientProcess, AutomationBridgeClient]]:
    proc = DesktopClientProcess(
        ctx.config,
        isolated_home=isolated_home,
        no_destructive=no_destructive,
        read_only=read_only,
        deny=deny,
        extra_env=extra_env,
    )
    try:
        try:
            bridge = proc.start(timeout=timeout, auto_initialize=auto_initialize)
        except ConnectionRefusedError:
            # Handle the brief window between NamedPipeServerStream bind() and WaitForConnectionAsync listen()
            if proc._proc is None or proc._proc.poll() is not None:
                raise
            proc.stop(timeout=stop_timeout)
            proc = DesktopClientProcess(
                ctx.config,
                isolated_home=isolated_home,
                no_destructive=no_destructive,
                read_only=read_only,
                deny=deny,
                extra_env=extra_env,
            )
            bridge = proc.start(timeout=timeout, auto_initialize=auto_initialize)
        if auto_initialize and auto_login_user is not None:
            login_bridge(bridge, ctx, proc, auto_login_user)
        yield proc, bridge
    finally:
        proc.stop(timeout=stop_timeout)


class SharedClientTestCase(unittest.TestCase):
    """Class-scoped DesktopClientProcess sharing to keep E2E execution fast without state leaks."""

    LOGIN_ROLE: str | None = "engineer"
    NO_DESTRUCTIVE: bool = False
    READ_ONLY: bool = False
    DENY: str | None = None

    ctx: E2EContext
    client_proc: DesktopClientProcess
    bridge: AutomationBridgeClient
    shutdown_metrics: ShutdownMetrics | None = None

    @classmethod
    def setUpClass(cls) -> None:
        super().setUpClass()
        cls.ctx = get_e2e_context()
        cls.client_proc = DesktopClientProcess(
            cls.ctx.config,
            no_destructive=cls.NO_DESTRUCTIVE,
            read_only=cls.READ_ONLY,
            deny=cls.DENY,
        )
        try:
            cls.bridge = cls.client_proc.start(timeout=45.0, auto_initialize=True)
            if cls.LOGIN_ROLE is not None:
                user = cls.ctx.user_for(cls.LOGIN_ROLE)
                login_bridge(cls.bridge, cls.ctx, cls.client_proc, user)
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

    def ensure_logged_in(self, role: str | None = None) -> dict[str, Any]:
        target_role = role or self.LOGIN_ROLE or "engineer"
        user = self.ctx.user_for(target_role)
        status = self.bridge.call("session.status")
        if status.get("loggedIn") and status.get("account") == user.login:
            return status
        login_bridge(self.bridge, self.ctx, self.client_proc, user)
        return self.bridge.call("session.status")

    def close_open_dialogs_best_effort(self) -> None:
        try:
            open_dialogs = self.bridge.call("dialogs.list", timeout=5.0)
            for dlg in reversed(open_dialogs or []):
                results = dlg.get("results") or []
                choice = "Cancel" if "Cancel" in results else (results[0] if results else "OK")
                self.bridge.call(
                    "dialogs.respond",
                    {"id": dlg["id"], "result": choice},
                    raise_on_failure=False,
                    timeout=5.0,
                )
        except Exception:
            pass


def create_isolated_server_folder(
    admin_sess: AuthenticatedSession,
    parent_dir_id: int,
    name_prefix: str,
) -> tuple[int, str, str]:
    """Create a fresh hp.directory under parent_dir_id and return (id, name, tree_rel_path)."""
    folder_name = unique_name(name_prefix)
    dir_id = int(
        admin_sess.execute_kw(
            "hp.directory",
            "create",
            [{"name": folder_name, "parent_id": parent_dir_id}],
        )
    )
    row = admin_sess.execute_kw(
        "hp.directory",
        "read",
        [[dir_id], ["complete_name"]],
    )[0]
    complete = (row.get("complete_name") or "").replace("\\", "/").strip("/")
    parts = [p.strip() for p in complete.split("/") if p.strip()]
    rel_path = "/".join(parts[1:]) if len(parts) > 1 else folder_name
    return dir_id, folder_name, rel_path


def seed_entry_with_version(
    admin_sess: AuthenticatedSession,
    dir_id: int,
    name: str,
    type_id: int,
    content: bytes,
    preview_b64: str | None = None,
    child_version_ids: list[int] | None = None,
) -> tuple[int, int]:
    entry_id = int(
        admin_sess.execute_kw(
            "hp.entry",
            "create",
            [{"name": name, "dir_id": dir_id, "type_id": type_id}],
        )
    )
    vals: dict[str, Any] = {
        "entry_id": entry_id,
        "dir_id": dir_id,
        "file_contents": base64.b64encode(content).decode("ascii"),
    }
    if preview_b64 is not None:
        vals["preview_image"] = preview_b64
    if child_version_ids:
        vals["child_ids"] = [(6, 0, child_version_ids)]
    version_id = int(admin_sess.execute_kw("hp.version", "create", [vals]))
    return entry_id, version_id


def seed_bulk_entries(
    admin_sess: AuthenticatedSession,
    dir_id: int,
    txt_type_id: int,
    count: int = 150,
    prefix: str = "item",
) -> list[int]:
    """Create `count` hp.entry + hp.version records in `dir_id` using batch RPC."""
    entry_vals = [
        {"name": f"{prefix}_{i:04d}.txt", "dir_id": dir_id, "type_id": txt_type_id}
        for i in range(count)
    ]
    raw_eids = admin_sess.execute_kw("hp.entry", "create", [entry_vals])
    entry_ids = [int(eid) for eid in raw_eids]
    ver_vals = [
        {
            "entry_id": eid,
            "dir_id": dir_id,
            "file_contents": base64.b64encode(f"bulk payload {idx:04d} {'x' * ((idx % 17) * 8)}\n".encode("ascii")).decode("ascii"),
        }
        for idx, eid in enumerate(entry_ids)
    ]
    admin_sess.execute_kw("hp.version", "create", [ver_vals])
    return entry_ids


def copy_kitbot_screw_assembly(repo_root: Path, dest_dir: Path) -> tuple[Path, list[Path]]:
    """Copy KitBot ScrewAndNutsAssembly (.SLDASM + 3 .SLDPRT) into dest_dir."""
    src_root = repo_root / KITBOT_SUBDIR
    dest_dir.mkdir(parents=True, exist_ok=True)
    assy_src = src_root / KITBOT_SCREW_ASSY
    if not assy_src.is_file():
        raise FileNotFoundError(f"Missing KitBot assembly fixture: {assy_src}")
    assy_dst = dest_dir / KITBOT_SCREW_ASSY
    shutil.copy2(assy_src, assy_dst)

    part_dsts: list[Path] = []
    for part_name in KITBOT_SCREW_PARTS:
        part_src = src_root / part_name
        if not part_src.is_file():
            raise FileNotFoundError(f"Missing KitBot part fixture: {part_src}")
        dst = dest_dir / part_name
        shutil.copy2(part_src, dst)
        part_dsts.append(dst)
    return assy_dst, part_dsts


def copy_large_solidworks_file(
    repo_root: Path,
    dest_dir: Path,
    filename: str = "large_part.sldprt",
) -> Path:
    """Copy support_files/new.SLDPRT (~42.3 MiB > 8 MiB chunk threshold, self-contained part) into dest_dir."""
    src = repo_root / "support_files" / "new.SLDPRT"
    if not src.is_file():
        raise FileNotFoundError(f"Missing large SolidWorks fixture: {src}")
    dest_dir.mkdir(parents=True, exist_ok=True)
    dst = dest_dir / filename
    shutil.copy2(src, dst)
    return dst


def make_large_payload_file(
    dest_dir: Path,
    filename: str = "large_payload.txt",
    size_bytes: int = 9_600_000,
) -> Path:
    """Create a deterministic >8 MiB file (exercising multi-chunk hp.upload & download)."""
    dest_dir.mkdir(parents=True, exist_ok=True)
    dst = dest_dir / filename
    pattern = b"HACKPDM_E2E_CHUNKED_8MIB_PAYLOAD_"
    block = (pattern * ((65536 // len(pattern)) + 1))[:65536]
    remaining = size_bytes
    with open(dst, "wb") as fh:
        while remaining > 0:
            chunk = block if remaining >= len(block) else block[:remaining]
            fh.write(chunk)
            remaining -= len(chunk)
    return dst


@contextmanager
def temporary_hp_settings(
    admin_sess: AuthenticatedSession,
    overrides: dict[str, tuple[str, str, Any]],
) -> Iterator[None]:
    """Temporarily update or create hp.settings keys and restore exact prior state on exit.

    ``overrides`` maps ``setting_name -> (setting_type, field_name, new_value)``,
    e.g. ``{"client_version": ("char", "char_value", ">=99.0.0")}``.
    """
    names = list(overrides.keys())
    existing = admin_sess.execute_kw(
        "hp.settings",
        "search_read",
        [[("name", "in", names)]],
        {"fields": ["id", "name", "type", "bool_value", "int_value", "char_value", "float_value"]},
    )
    by_name = {row["name"]: row for row in existing}
    created_ids: list[int] = []
    try:
        for name, (stype, field_name, new_val) in overrides.items():
            if name in by_name:
                admin_sess.execute_kw(
                    "hp.settings",
                    "write",
                    [[by_name[name]["id"]], {"type": stype, field_name: new_val}],
                )
            else:
                new_id = int(
                    admin_sess.execute_kw(
                        "hp.settings",
                        "create",
                        [{"name": name, "type": stype, field_name: new_val}],
                    )
                )
                created_ids.append(new_id)
        yield
    finally:
        field_map = {
            "bool": "bool_value",
            "int": "int_value",
            "char": "char_value",
            "float": "float_value",
        }
        first_err: Exception | None = None
        for _, orig in by_name.items():
            try:
                orig_type = orig.get("type") or ""
                fname = field_map.get(orig_type)
                vals: dict[str, Any] = {}
                if orig_type:
                    vals["type"] = orig_type
                if fname:
                    vals[fname] = orig.get(fname)
                if vals:
                    admin_sess.execute_kw(
                        "hp.settings",
                        "write",
                        [[orig["id"]], vals],
                    )
            except Exception as exc:
                if first_err is None:
                    first_err = exc
        for cid in created_ids:
            try:
                admin_sess.execute_kw("hp.settings", "unlink", [[cid]])
            except Exception as exc:
                if first_err is None:
                    first_err = exc
        if first_err is not None:
            raise first_err


def safe_permanent_delete(admin_sess: AuthenticatedSession, entry_ids: list[int]) -> None:
    ids = [int(i) for i in entry_ids if i]
    if not ids:
        return
    try:
        admin_sess.execute_kw("hp.entry", "permanent_delete", [ids])
    except Exception:
        pass


def safe_unlink(admin_sess: AuthenticatedSession, model: str, rec_ids: list[int]) -> None:
    ids = [int(i) for i in rec_ids if i]
    if not ids:
        return
    try:
        existing = admin_sess.execute_kw(model, "search", [[("id", "in", ids)]])
        if existing:
            admin_sess.execute_kw(model, "unlink", [existing])
    except Exception:
        pass


def wait_file_manager_idle(bridge: AutomationBridgeClient, timeout: float = 25.0) -> dict[str, Any]:
    def _done() -> dict[str, Any] | None:
        st = bridge.call("file_manager.state", {"rows": 5}, timeout=10.0)
        if st.get("IsTreeLoaded") and not st.get("IsTreeLoading") and not st.get("IsEntriesLoading"):
            return st
        return None

    return wait_until(_done, timeout=timeout, interval=0.15, desc="FileManager idle")


def wait_graph_idle(bridge: AutomationBridgeClient, timeout: float = 20.0) -> bool:
    def _done() -> bool:
        busy = bridge.call(
            "vm.get",
            {"vm": "DependencyGraphViewModel", "property": "IsGraphLoading"},
            timeout=10.0,
        )
        return busy is False

    return bool(wait_until(_done, timeout=timeout, interval=0.15, desc="DependencyGraph idle"))


def assert_read_only_file(testcase: unittest.TestCase, path: Path) -> None:
    testcase.assertTrue(path.is_file(), f"Expected file to exist: {path}")
    mode = stat.S_IMODE(path.stat().st_mode)
    testcase.assertEqual(
        mode & 0o222,
        0,
        f"Expected read-only permissions on {path}, got mode {oct(mode)}",
    )


def assert_writable_file(testcase: unittest.TestCase, path: Path) -> None:
    testcase.assertTrue(path.is_file(), f"Expected file to exist: {path}")
    mode = stat.S_IMODE(path.stat().st_mode)
    testcase.assertNotEqual(
        mode & stat.S_IWUSR,
        0,
        f"Expected user-writable permissions on {path}, got mode {oct(mode)}",
    )


def assert_command_error(
    testcase: unittest.TestCase,
    fn: Callable[[], Any],
    expected_codes: str | tuple[str, ...] | list[str],
) -> AutomationCommandError:
    codes = (expected_codes,) if isinstance(expected_codes, str) else tuple(expected_codes)
    try:
        res = fn()
    except AutomationCommandError as exc:
        testcase.assertIn(
            exc.code,
            codes,
            f"Expected command error code in {codes!r}, got {exc.code!r}: {exc.message}",
        )
        return exc
    testcase.fail(f"Expected AutomationCommandError in {codes!r}, but succeeded with {res!r}.")
    raise AssertionError("unreachable")


def parse_vector4(raw: Any) -> tuple[int, int, int, int] | None:
    """Parse UiSettings Vector4<int> serialized as '(x, y, z, w)' or dict."""
    if isinstance(raw, dict):
        return (
            int(raw.get("x", 0)),
            int(raw.get("y", 0)),
            int(raw.get("z", 0)),
            int(raw.get("w", 0)),
        )
    if isinstance(raw, str):
        m = re.match(r"^\s*\(?\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*,\s*(-?\d+)\s*\)?\s*$", raw)
        if m:
            return tuple(int(g) for g in m.groups())  # type: ignore[return-value]
    return None


def find_x11_window(proc: DesktopClientProcess, title_prefix: str) -> str | None:
    """Return X11 window id (hex string) owned by `proc` matching `title_prefix`, if `wmctrl` is available."""
    wmctrl = shutil.which("wmctrl")
    if wmctrl is None:
        return None
    env = dict(os.environ)
    if proc.config.display:
        env["DISPLAY"] = proc.config.display
    probe = subprocess.run(
        [wmctrl, "-lp"],
        env=env,
        text=True,
        capture_output=True,
        timeout=5.0,
        check=False,
    )
    if probe.returncode != 0:
        return None
    app_pid = (proc._discovery_info or {}).get("pid")
    if not isinstance(app_pid, int) and proc._proc is not None:
        app_pid = proc._proc.pid
    pre_existing = getattr(proc, "_pre_existing_window_ids", set())
    for line in probe.stdout.splitlines():
        parts = line.split(None, 4)
        if len(parts) < 5:
            continue
        win_id, _, pid_str, _, title = parts
        win_pid = int(pid_str) if pid_str.isdigit() else -1
        if not (title == title_prefix or title.startswith(title_prefix)):
            continue
        if isinstance(app_pid, int) and win_pid == app_pid:
            return win_id
        if win_pid == 0 and win_id not in pre_existing:
            return win_id
    return None


def resize_x11_window(proc: DesktopClientProcess, win_id: str, width: int, height: int) -> bool:
    wmctrl = shutil.which("wmctrl")
    if wmctrl is None:
        return False
    env = dict(os.environ)
    if proc.config.display:
        env["DISPLAY"] = proc.config.display
    subprocess.run(
        [wmctrl, "-i", "-r", win_id, "-b", "remove,maximized_vert,maximized_horz"],
        env=env,
        text=True,
        capture_output=True,
        timeout=5.0,
        check=False,
    )
    res = subprocess.run(
        [wmctrl, "-i", "-r", win_id, "-e", f"0,-1,-1,{int(width)},{int(height)}"],
        env=env,
        text=True,
        capture_output=True,
        timeout=5.0,
        check=False,
    )
    return res.returncode == 0


def get_x11_window_props(proc: DesktopClientProcess, win_id: str, *prop_names: str) -> str:
    xprop = shutil.which("xprop")
    if xprop is None:
        return ""
    env = dict(os.environ)
    if proc.config.display:
        env["DISPLAY"] = proc.config.display
    res = subprocess.run(
        [xprop, "-id", win_id, *prop_names],
        env=env,
        text=True,
        capture_output=True,
        timeout=5.0,
        check=False,
    )
    return res.stdout if res.returncode == 0 else ""
