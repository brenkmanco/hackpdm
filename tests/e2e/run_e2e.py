#!/usr/bin/env python3
"""Unified CLI entrypoint for HackPDM opaque-box E2E tests and infra self-check."""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import threading
import time
from typing import Any
from uuid import uuid4

# Ensure repo root is importable when invoked as `python3 tests/e2e/run_e2e.py`.
_REPO_ROOT = Path(__file__).resolve().parents[2]
if str(_REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(_REPO_ROOT))

from tests.e2e.harness.client_driver import (  # noqa: E402
    AutomationBridgeClient,
    DesktopClientProcess,
    HeadlessDisplayUnavailableError,
    check_display_available,
    ensure_client_built,
)
from tests.e2e.harness.config import E2EConfig  # noqa: E402
from tests.e2e.harness.docker_stack import EphemeralOdooStack  # noqa: E402
from tests.e2e.harness.odoo_rpc import OdooJsonRpcClient  # noqa: E402
from tests.e2e.harness.reporting import (  # noqa: E402
    E2ERunner,
    E2ESuiteReport,
    E2ETestCaseResult,
    TestRegistry,
    VALID_TIERS,
)
from tests.e2e.harness.seed_e2e import seed_vault  # noqa: E402


_CLI_ARG_SPECS: tuple[tuple[str, dict[str, Any]], ...] = (
    ("--suite", {"choices": ("all", "security", "client", "self-check"), "default": "all",
                 "help": "Test suite to run (default: all)"}),
    ("--tier", {"default": "all",
                "help": "Tier filter: 1, 2, 3, 4, comma-separated (e.g. 1,2), or all (default: all)"}),
    ("--odoo-url", {"default": None,
                    "help": "External Odoo base URL (skips ephemeral Docker lifecycle when set)"}),
    ("--odoo-port", {"type": int, "default": None,
                     "help": "Host loopback port for ephemeral Odoo container (default: 28069; port 8069 refused)"}),
    ("--db", {"default": None, "help": "Odoo database name (default: e2e_hackpdm)"}),
    ("--skip-client-build", {"action": "store_true",
                             "help": "Skip `dotnet build Src/HackPDM/HackPDM.csproj -f net10.0-desktop`"}),
    ("--client-bin", {"default": None, "help": "Path to prebuilt HackPDM.dll"}),
    ("--keep-stack", {"action": "store_true",
                      "help": "Keep ephemeral e2e_* Docker containers running after exit"}),
    ("--baseline-mode", {"action": "store_true",
                         "help": "Mark report as pre-fix baseline mode (records failures transparently; "
                                 "still exits 1 unless --allow-baseline-failures is set)"}),
    ("--allow-baseline-failures", {"action": "store_true",
                                   "help": "Exit 0 when tests fail under --baseline-mode "
                                           "(requires --baseline-mode; failures remain recorded in report)"}),
    ("--headless-ok", {"action": "store_true",
                       "help": "Cleanly skip desktop UI tests if neither xvfb-run nor a live X11 DISPLAY exists"}),
    ("--artifacts-dir", {"default": None, "help": "Directory for logs and isolated client workspaces"}),
    ("--json-out", {"default": None, "help": "Optional output path for structured JSON summary report"}),
    ("--filter", {"dest": "name_filter", "default": None, "help": "Substring filter on test IDs"}),
)


def assert_true(cond: bool, msg: str) -> None:
    if not cond:
        raise AssertionError(msg)


def _parse_tiers(tier_arg: str) -> set[int] | None:
    raw = (tier_arg or "all").strip().lower()
    if raw == "all":
        return None
    selected: set[int] = set()
    for part in raw.split(","):
        part = part.strip()
        if not part:
            continue
        val = int(part)
        if val not in VALID_TIERS:
            raise ValueError(f"Invalid tier {val!r}; expected 1..4 or 'all'.")
        selected.add(val)
    return selected or None


def _docker_lines(args: list[str]) -> list[str]:
    proc = subprocess.run(["docker", *args], text=True, capture_output=True, timeout=15.0, check=False)
    return [line.strip() for line in (proc.stdout or "").splitlines() if line.strip()]


def _list_stray_e2e_docker(prefix: str = "e2e_") -> tuple[list[str], list[str]]:
    return (
        _docker_lines(["ps", "-a", "--filter", f"name={prefix}", "--format", "{{.Names}}"]),
        _docker_lines(["network", "ls", "--filter", f"name={prefix}", "--format", "{{.Name}}"]),
    )


def _run_uds_protocol_self_check() -> None:
    sock_path = Path(f"/tmp/e2e_bridge_sc_{os.getpid()}_{uuid4().hex[:6]}.sock")
    if sock_path.exists():
        sock_path.unlink()
    srv = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    srv.bind(str(sock_path))
    srv.listen(1)

    static_results: dict[str, dict[str, Any]] = {
        "ping": {"pong": True, "time": "2026-12-03T00:00:00Z"},
        "commands.list": {"commands": [{"name": "nav.current"}]},
        "events.subscribe": {"subscribed": True, "lastSequence": 0},
        "$/cancelRequest": {"cancelled": True},
    }

    def _serve() -> None:
        try:
            conn, _ = srv.accept()
        except OSError:
            return
        with conn:
            def _send(payload: dict[str, Any]) -> None:
                conn.sendall((json.dumps(payload) + "\n").encode("utf-8"))

            for line in conn.makefile("r", encoding="utf-8"):
                req = json.loads(line)
                rid = req.get("id")
                method = req.get("method")
                params = req.get("params") or {}
                if method == "initialize":
                    assert_true(params.get("token") == "e2e-self-check-token", "token mismatch")
                    body: dict[str, Any] = {"result": {"protocolVersion": "1.0", "commandCount": 1}}
                elif method in static_results:
                    body = {"result": static_results[method]}
                elif method == "commands.invoke":
                    _send({
                        "jsonrpc": "2.0",
                        "method": "event",
                        "params": {"seq": 1, "kind": "ui.navigated", "payload": {"page": "HackFileManager"}},
                    })
                    body = {"result": {"ok": True, "value": {"page": "HackFileManagerView"}}}
                else:
                    body = {"error": {"code": -32601, "message": "not found"}}
                _send({"jsonrpc": "2.0", "id": rid, **body})

    t = threading.Thread(target=_serve, daemon=True)
    t.start()
    try:
        with AutomationBridgeClient(sock_path, "e2e-self-check-token") as cli:
            init = cli.initialize()
            assert_true(init.get("protocolVersion") == "1.0", f"bad init: {init!r}")
            assert_true(cli.ping().get("pong") is True, "ping failed")
            assert_true(len(cli.list_commands()) == 1, "commands.list failed")
            cli.subscribe("ui.")
            val = cli.call("nav.current")
            assert_true(val.get("page") == "HackFileManagerView", f"unexpected call val: {val!r}")
            ev = cli.wait_event(lambda e: e.get("kind") == "ui.navigated", timeout=3.0)
            assert_true(ev.get("payload", {}).get("page") == "HackFileManager", f"bad event: {ev!r}")
            assert_true(cli.cancel(123) is True, "cancel failed")
    finally:
        srv.close()
        t.join(timeout=2.0)
        if sock_path.exists():
            sock_path.unlink()


def _check_rbac_roles(rpc: OdooJsonRpcClient, vault: Any) -> dict[str, int]:
    role_sessions: dict[str, int] = {}
    for role_name, user in (
        ("viewer", vault.viewer),
        ("engineer", vault.engineer),
        ("pdm_admin", vault.pdm_admin),
        ("sys_admin", vault.sys_admin),
    ):
        sess = rpc.authenticate(user.login, user.password)
        dirs = sess.search_read("hp.directory", [("id", "=", vault.root_dir_id)], fields=["id", "name"])
        assert_true(len(dirs) == 1 and dirs[0]["name"] == "root", f"{role_name} failed to read root dir: {dirs!r}")
        entries = sess.search_read("hp.entry", [("id", "=", vault.sample_entries["clean"])], fields=["id", "name"])
        assert_true(len(entries) == 1, f"{role_name} failed to read sample entry: {entries!r}")
        if role_name in ("pdm_admin", "sys_admin"):
            rows = sess.search_read(
                "hp.settings",
                [("name", "=", "client_version")],
                fields=["id", "name", "type", "char_value"],
                limit=1,
            )
            assert_true(len(rows) == 1, f"{role_name} failed to read hp.settings")
        role_sessions[role_name] = sess.uid
    return role_sessions


def _base_metadata(config: E2EConfig, allow_baseline_failures: bool, **extra: Any) -> dict[str, Any]:
    return {
        "mode": "baseline" if config.baseline_mode else "strict",
        "allow_baseline_failures": bool(config.baseline_mode and allow_baseline_failures),
        "odoo_url": config.odoo_url,
        "db_name": config.db_name,
        **extra,
    }


def _self_check_login_and_nav(
    bridge: AutomationBridgeClient, config: E2EConfig, client_proc: DesktopClientProcess, vault: Any
) -> dict[str, Any]:
    login_res = bridge.call(
        "session.login",
        {
            "address": "127.0.0.1",
            "port": str(config.odoo_port),
            "https": False,
            "database": config.db_name,
            "user": vault.engineer.login,
            "password": vault.engineer.password,
            "vault_path": str(client_proc.vault_dir),
        },
        timeout=60.0,
    )
    assert_true(
        isinstance(login_res, dict) and login_res.get("loggedIn") is True, f"session.login failed: {login_res!r}"
    )
    nav_res = bridge.call("nav.go", {"page": "HackFileManager"}, timeout=20.0)
    assert_true(
        isinstance(nav_res, dict) and nav_res.get("shown") is True, f"nav.go HackFileManager failed: {nav_res!r}"
    )
    snap = bridge.call("ui.snapshot", {"mode": "flat", "max_nodes": 200}, timeout=15.0)
    assert_true(isinstance(snap, dict) and bool(snap.get("windows")), f"ui.snapshot returned no windows: {snap!r}")
    return {"login": login_res, "nav": nav_res}


def _self_check_stop_client(client_proc: DesktopClientProcess, metadata: dict[str, Any]) -> Any:
    metrics = client_proc.stop(timeout=10.0)
    metadata.update(
        {
            "client_shutdown_ms": round(metrics.elapsed_ms, 2),
            "client_exit_code": metrics.exit_code,
            "client_clean_exit": metrics.clean_exit,
            "client_discovery_cleaned": metrics.discovery_cleaned,
            "discovery_cleaned": metrics.discovery_cleaned,
            "client_timed_out": metrics.timed_out,
        }
    )
    assert_true(metrics.clean_exit, f"Client shutdown not clean: {metrics}")
    assert_true(metrics.discovery_cleaned, f"Discovery file not cleaned: {metrics}")
    return metrics


def _run_self_check(config: E2EConfig, allow_baseline_failures: bool = False) -> E2ESuiteReport:
    started_at = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    t_suite_start = time.perf_counter()
    results: list[E2ETestCaseResult] = []
    metadata = _base_metadata(config, allow_baseline_failures, headless_ok=config.headless_ok)

    def _append_result(
        step_id: str, status: str, dur: float = 0.0, message: str = "", tier_num: int = 1, feat: str = "F1"
    ) -> None:
        results.append(E2ETestCaseResult(step_id, status, dur, tier_num, feat, message))
        suffix = (f" ({dur:.2f}s)" if dur or status == "passed" else "") + (f" - {message}" if message else "")
        print(f"  {status.upper():7s} [T{tier_num}/{feat}] {step_id}{suffix}", flush=True)

    def _record_step(step_id: str, fn, tier_num: int = 1, feat: str = "F1") -> Any:
        t0 = time.perf_counter()
        try:
            value = fn()
            _append_result(step_id, "passed", round(time.perf_counter() - t0, 4), "", tier_num, feat)
            return value
        except Exception as exc:
            _append_result(
                step_id, "failed", round(time.perf_counter() - t0, 4), f"{type(exc).__name__}: {exc}", tier_num, feat
            )
            return None

    def _run_desktop_phase(vault: Any) -> None:
        if config.skip_client_build and not config.resolved_client_bin.is_file():
            msg = f"Skipped (--skip-client-build set and prebuilt binary absent at {config.resolved_client_bin})"
            _append_result("self_check.desktop_client_live", "skipped", message=msg)
            return
        try:
            metadata["display_mode"] = check_display_available(config)[0]
        except HeadlessDisplayUnavailableError as exc:
            status = "skipped" if config.headless_ok else "failed"
            prefix = (
                "Skipped (--headless-ok)" if config.headless_ok else "No display available and --headless-ok not set"
            )
            _append_result("self_check.desktop_client_phase", status, message=f"{prefix}: {exc}")
            return
        if vault is None or _record_step("self_check.client_build", lambda: ensure_client_built(config)) is None:
            return

        client_proc = DesktopClientProcess(config)
        bridge = _record_step(
            "self_check.client_launch_and_initialize", lambda: client_proc.start(timeout=45.0, auto_initialize=True)
        )
        try:
            if bridge is None:
                return
            _record_step(
                "self_check.bridge_ping",
                lambda: assert_true(bridge.ping().get("pong") is True, "ping did not return pong=True"),
            )
            _record_step(
                "self_check.bridge_commands_list",
                lambda: assert_true(len(bridge.list_commands()) >= 20, "expected >= 20 automation commands"),
            )
            _record_step(
                "self_check.session_login_nav_snapshot",
                lambda: _self_check_login_and_nav(bridge, config, client_proc, vault),
            )
        finally:
            _record_step("self_check.client_clean_shutdown", lambda: _self_check_stop_client(client_proc, metadata))

    stack: EphemeralOdooStack | None = None
    try:
        if not config.external_odoo:
            stack = EphemeralOdooStack(config)
            _record_step(
                "self_check.docker_stack_start",
                lambda: (stack.start(), assert_true(stack.is_running(), "stack not running")),
            )
        else:
            print(f"Using external Odoo URL {config.odoo_url} (db={config.db_name})", flush=True)
        if stack is None and not config.external_odoo:
            raise RuntimeError("Docker stack initialization did not complete.")

        rpc = OdooJsonRpcClient(config.odoo_url, config.db_name)

        def _check_rpc_version():
            ver = rpc.version()
            assert_true(isinstance(ver, dict) and "server_version" in ver, f"Unexpected version payload: {ver!r}")
            metadata["odoo_server_version"] = ver.get("server_version")
            return ver

        _record_step("self_check.odoo_rpc_version", _check_rpc_version)
        admin_session = _record_step(
            "self_check.odoo_admin_auth", lambda: rpc.authenticate(config.admin_login, config.admin_password)
        )
        vault = None
        if admin_session is not None:
            def _seed_and_check():
                seeded = seed_vault(admin_session)
                assert_true(seeded.root_dir_id == 1, f"Expected root_dir_id == 1, got {seeded.root_dir_id}")
                assert_true(seeded.sample_release_id > 0, "Expected seeded release_id > 0")
                assert_true(seeded.sample_review_id > 0, "Expected seeded review_id > 0")
                return seeded

            vault = _record_step("self_check.seed_vault", _seed_and_check)
        if vault is not None:
            _record_step("self_check.rbac_4_roles_jsonrpc", lambda: _check_rbac_roles(rpc, vault))
        _record_step("self_check.bridge_protocol_ndjson", _run_uds_protocol_self_check)
        _run_desktop_phase(vault)
    finally:
        if stack is not None and not config.keep_stack:
            stack.stop()

    if stack is not None and not config.keep_stack:
        def _verify_docker_hygiene() -> None:
            containers, networks = _list_stray_e2e_docker(config.container_prefix)
            assert_true(
                not containers and not networks,
                f"Stray e2e_* docker resources found: containers={containers}, networks={networks}",
            )

        _record_step("self_check.docker_hygiene", _verify_docker_hygiene)

    return E2ERunner.aggregate_report(
        suite_name="self-check",
        records=results,
        started_at=started_at,
        duration_s=time.perf_counter() - t_suite_start,
        baseline_mode=config.baseline_mode,
        metadata=metadata,
    )


def _run_unittest_suites(
    config: E2EConfig,
    suite_name: str,
    tiers: set[int] | None,
    name_filter: str | None,
    allow_baseline_failures: bool = False,
) -> E2ESuiteReport:
    e2e_root = config.repo_root / "tests" / "e2e"
    registry = TestRegistry()
    for subdir in ("security", "client"):
        if suite_name in ("all", subdir):
            registry.discover(e2e_root / subdir, top_level_dir=config.repo_root)

    filtered = registry.filtered_suite(tiers=tiers, name_filter=name_filter)
    if filtered.countTestCases() == 0:
        raise RuntimeError(
            f"No E2E test cases matched suite={suite_name!r}, tiers={tiers!r}, filter={name_filter!r}."
        )

    stack: EphemeralOdooStack | None = None
    try:
        if not config.external_odoo:
            stack = EphemeralOdooStack(config)
            stack.start()
            rpc = OdooJsonRpcClient(config.odoo_url, config.db_name)
            seed_vault(rpc.authenticate(config.admin_login, config.admin_password))

        if suite_name in ("all", "client") and not config.skip_client_build:
            try:
                check_display_available(config)
                os.environ["HACKPDM_E2E_CLIENT_BIN"] = str(ensure_client_built(config))
                os.environ["HACKPDM_E2E_SKIP_CLIENT_BUILD"] = "1"
            except HeadlessDisplayUnavailableError:
                if not config.headless_ok:
                    raise

        os.environ.update(
            {
                "HACKPDM_E2E_ODOO_URL": config.odoo_url,
                "HACKPDM_E2E_DB": config.db_name,
                "HACKPDM_E2E_ARTIFACTS_DIR": str(config.artifacts_dir),
                "HACKPDM_E2E_HEADLESS_OK": "1" if config.headless_ok else "0",
            }
        )
        runner = E2ERunner(suite_name=suite_name, baseline_mode=config.baseline_mode)
        return runner.run_suite(filtered, metadata=_base_metadata(config, allow_baseline_failures))
    finally:
        if stack is not None and not config.keep_stack:
            stack.stop()


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="HackPDM opaque-box E2E test runner (Odoo 16.0 + Desktop client)"
    )
    for flag, kwargs in _CLI_ARG_SPECS:
        parser.add_argument(flag, **kwargs)
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_arg_parser().parse_args(argv)
    try:
        tiers = _parse_tiers(args.tier)
        config = E2EConfig.from_env_and_args(args)
        if args.allow_baseline_failures and not config.baseline_mode:
            raise ValueError(
                "--allow-baseline-failures requires --baseline-mode (or HACKPDM_E2E_BASELINE_MODE=1)."
            )
    except Exception as exc:
        print(f"Configuration error: {exc}", file=sys.stderr)
        return 2

    try:
        report = (
            _run_self_check(config, allow_baseline_failures=args.allow_baseline_failures)
            if args.suite == "self-check"
            else _run_unittest_suites(
                config=config,
                suite_name=args.suite,
                tiers=tiers,
                name_filter=args.name_filter,
                allow_baseline_failures=args.allow_baseline_failures,
            )
        )
    except Exception as exc:
        print(f"E2E harness failure: {exc}", file=sys.stderr)
        return 2

    print()
    print(report.format_console_summary())
    if args.json_out:
        print(f"JSON report written to: {report.write_json(args.json_out)}")

    if report.ok:
        return 0
    if config.baseline_mode and args.allow_baseline_failures:
        print(
            f"Baseline mode (--allow-baseline-failures): exiting 0 despite "
            f"{report.failed} failed and {report.errors} error test(s); failures remain recorded in report.",
            flush=True,
        )
        return 0
    return 1


if __name__ == "__main__":
    sys.exit(main())
