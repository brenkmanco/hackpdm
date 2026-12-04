"""Ephemeral Docker Compose-free Postgres 15 + Odoo 16.0 stack for E2E tests."""

from __future__ import annotations

import atexit
from pathlib import Path
import shutil
import signal
import subprocess
import threading
import time
from typing import Sequence
import urllib.error
import urllib.request
from uuid import uuid4

from tests.e2e.harness.config import (
    E2EConfig,
    FORBIDDEN_CONTAINER_SUBSTRINGS,
    FORBIDDEN_MANAGED_PORTS,
)


ADDONS_PATH_ARG = "--addons-path=/usr/lib/python3/dist-packages/odoo/addons,/mnt/extra-addons"


class DockerStackError(RuntimeError):
    """Raised when the ephemeral Docker Odoo/PostgreSQL stack fails."""


class EphemeralOdooStack:
    """Context manager controlling an isolated e2e_* Postgres 15 + Odoo 16.0 stack.

    Invariants enforced:
    - Container and network names always start with ``e2e_``.
    - Host port ``8069`` and Postgres port ``5432`` are never published on the host.
    - Only ``Odoo/addons/hackpdm`` is bind-mounted (read-only) into the Odoo container.
    - ``atexit`` and ``SIGINT``/``SIGTERM`` clean up containers and networks unless ``keep_stack=True``.
    """

    def __init__(self, config: E2EConfig, run_tag: str | None = None) -> None:
        self.config = config
        self.config.validate_safety()
        if self.config.external_odoo:
            raise DockerStackError(
                "EphemeralOdooStack cannot manage containers when external_odoo=True."
            )

        self.run_tag = run_tag or uuid4().hex[:8]
        prefix = self.config.container_prefix.rstrip("_")
        self.net_name = f"{prefix}_net_{self.run_tag}"
        self.pg_name = f"{prefix}_pg_{self.run_tag}"
        self.odoo_name = f"{prefix}_odoo_{self.run_tag}"
        self._assert_safe_names()

        self._started = False
        self._cleaned = False
        self._atexit_registered = False
        self._prev_sigint = None
        self._prev_sigterm = None
        self._lock = threading.Lock()

    def _assert_safe_names(self) -> None:
        for name in (self.net_name, self.pg_name, self.odoo_name):
            if not name.startswith("e2e_"):
                raise DockerStackError(f"Unsafe Docker resource name {name!r}: must start with 'e2e_'.")
            lowered = name.lower()
            for bad in FORBIDDEN_CONTAINER_SUBSTRINGS:
                if bad in lowered:
                    raise DockerStackError(f"Unsafe Docker resource name {name!r}: matches {bad!r}.")
        if self.config.odoo_port in FORBIDDEN_MANAGED_PORTS:
            raise DockerStackError(f"Refusing to publish forbidden host port {self.config.odoo_port}.")

    def __enter__(self) -> "EphemeralOdooStack":
        self.start()
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        if not self.config.keep_stack:
            self.stop()

    @property
    def addon_host_dir(self) -> Path:
        return self.config.repo_root / "Odoo" / "addons" / "hackpdm"

    @property
    def _addon_mount_spec(self) -> str:
        return f"{self.addon_host_dir}:/mnt/extra-addons/hackpdm:ro"

    def _run_docker(
        self,
        args: Sequence[str],
        check: bool = True,
        capture_output: bool = True,
        timeout: float | None = 120.0,
    ) -> subprocess.CompletedProcess[str]:
        if shutil.which("docker") is None:
            raise DockerStackError("`docker` executable not found on PATH.")
        cmd = ["docker", *args]
        try:
            proc = subprocess.run(
                cmd,
                text=True,
                capture_output=capture_output,
                timeout=timeout,
                check=False,
            )
        except subprocess.TimeoutExpired as exc:
            raise DockerStackError(f"Docker command timed out after {timeout}s: {' '.join(cmd)}") from exc
        if check and proc.returncode != 0:
            raise DockerStackError(
                f"Docker command failed (rc={proc.returncode}): {' '.join(cmd)}\n"
                f"stdout: {proc.stdout}\nstderr: {proc.stderr}"
            )
        return proc

    def ensure_images(self) -> None:
        """Verify Docker daemon reachability and ensure Odoo/Postgres images exist."""
        self._run_docker(["info"], timeout=15.0)
        inspect_odoo = self._run_docker(
            ["image", "inspect", self.config.odoo_image], check=False, timeout=15.0
        )
        if inspect_odoo.returncode != 0 or self.config.build_odoo_image:
            dockerfile_dir = self.config.repo_root / "Odoo" / "ci"
            self._run_docker(
                ["build", "-t", self.config.odoo_image, str(dockerfile_dir)],
                timeout=600.0,
            )
        inspect_pg = self._run_docker(
            ["image", "inspect", self.config.pg_image], check=False, timeout=15.0
        )
        if inspect_pg.returncode != 0:
            self._run_docker(["pull", self.config.pg_image], timeout=300.0)

    def _register_cleanup_hooks(self) -> None:
        if not self._atexit_registered:
            atexit.register(self._atexit_cleanup)
            self._atexit_registered = True
        if threading.current_thread() is threading.main_thread():
            if self._prev_sigint is None:
                self._prev_sigint = signal.getsignal(signal.SIGINT)
                signal.signal(signal.SIGINT, self._handle_signal)
            if self._prev_sigterm is None:
                self._prev_sigterm = signal.getsignal(signal.SIGTERM)
                signal.signal(signal.SIGTERM, self._handle_signal)

    def _restore_signal_handlers(self) -> None:
        if threading.current_thread() is not threading.main_thread():
            return
        if self._prev_sigint is not None:
            signal.signal(signal.SIGINT, self._prev_sigint)
            self._prev_sigint = None
        if self._prev_sigterm is not None:
            signal.signal(signal.SIGTERM, self._prev_sigterm)
            self._prev_sigterm = None

    def _atexit_cleanup(self) -> None:
        if not self.config.keep_stack and not self._cleaned:
            self.stop()

    def _handle_signal(self, signum: int, frame) -> None:
        if not self.config.keep_stack:
            try:
                self.stop()
            except Exception:
                pass
        prev = self._prev_sigint if signum == signal.SIGINT else self._prev_sigterm
        self._restore_signal_handlers()
        if callable(prev):
            prev(signum, frame)
        elif prev == signal.SIG_DFL:
            raise KeyboardInterrupt if signum == signal.SIGINT else SystemExit(128 + signum)

    def start(self, wait_timeout: float = 120.0) -> "EphemeralOdooStack":
        """Create isolated network, start Postgres 15, initialize hackpdm DB, start Odoo 16."""
        self._assert_safe_names()
        if not self.addon_host_dir.is_dir():
            raise DockerStackError(f"HackPDM addon directory does not exist: {self.addon_host_dir}")

        self.config.artifacts_dir.mkdir(parents=True, exist_ok=True)
        self.ensure_images()
        self._register_cleanup_hooks()
        self._cleaned = False

        try:
            # Remove any stale resources sharing the exact same run_tag.
            self._remove_containers_and_network()

            # 1. Create dedicated bridge network.
            self._run_docker(["network", "create", self.net_name], timeout=30.0)
            self._started = True

            # 2. Start PostgreSQL 15 WITHOUT publishing port 5432 to host.
            self._run_docker(
                [
                    "run",
                    "-d",
                    "--name",
                    self.pg_name,
                    "--network",
                    self.net_name,
                    "-e",
                    "POSTGRES_USER=odoo",
                    "-e",
                    "POSTGRES_PASSWORD=odoo",
                    "-e",
                    "POSTGRES_DB=postgres",
                    self.config.pg_image,
                ],
                timeout=60.0,
            )
            self._wait_postgres_ready(timeout=60.0)

            # 3. Initialize database with hackpdm addon (--without-demo=all).
            init_log = self.config.artifacts_dir / "odoo-init.log"
            init_proc = self.run_odoo_cli(
                [
                    "-d",
                    self.config.db_name,
                    "-i",
                    "hackpdm",
                    "--without-demo=all",
                    "--stop-after-init",
                ],
                log_path=init_log,
                timeout=240.0,
            )
            if init_proc.returncode != 0:
                tail = "\n".join(init_proc.stdout.splitlines()[-60:])
                raise DockerStackError(
                    f"Odoo DB initialization failed (rc={init_proc.returncode}). Log: {init_log}\n{tail}"
                )

            module_state = self.exec_psql(
                "SELECT state FROM ir_module_module WHERE name = 'hackpdm';"
            ).strip()
            if module_state != "installed":
                raise DockerStackError(
                    f"Expected hackpdm module state 'installed', got {module_state!r}."
                )

            # 4. Start Odoo server bound ONLY to 127.0.0.1:<odoo_port>:8069.
            self._run_docker(
                [
                    "run",
                    "-d",
                    "--name",
                    self.odoo_name,
                    "--network",
                    self.net_name,
                    "-p",
                    f"127.0.0.1:{self.config.odoo_port}:8069",
                    "-e",
                    f"HOST={self.pg_name}",
                    "-e",
                    "USER=odoo",
                    "-e",
                    "PASSWORD=odoo",
                    "-v",
                    self._addon_mount_spec,
                    self.config.odoo_image,
                    "odoo",
                    "-d",
                    self.config.db_name,
                    f"--db-filter=^{self.config.db_name}$",
                    "--without-demo=all",
                    ADDONS_PATH_ARG,
                ],
                timeout=60.0,
            )

            self.wait_ready(timeout=wait_timeout)
            return self
        except Exception:
            if not self.config.keep_stack:
                self.stop()
            raise

    def _wait_postgres_ready(self, timeout: float = 60.0) -> None:
        deadline = time.monotonic() + timeout
        last_err = ""
        while time.monotonic() < deadline:
            proc = self._run_docker(
                ["exec", self.pg_name, "pg_isready", "-U", "odoo"],
                check=False,
                timeout=10.0,
            )
            if proc.returncode == 0:
                return
            last_err = proc.stderr or proc.stdout
            time.sleep(0.5)
        raise DockerStackError(f"PostgreSQL {self.pg_name} did not become ready within {timeout}s: {last_err}")

    def wait_ready(self, timeout: float = 120.0) -> None:
        """Poll GET <odoo_url>/web/health until HTTP 200 is returned."""
        health_url = f"{self.config.odoo_url}/web/health"
        deadline = time.monotonic() + timeout
        last_error: str | None = None
        while time.monotonic() < deadline:
            if not self.is_running():
                logs = self._read_odoo_logs(tail=80)
                raise DockerStackError(
                    f"Odoo container {self.odoo_name} exited prematurely while waiting for readiness.\n{logs}"
                )
            try:
                req = urllib.request.Request(health_url, method="GET")
                with urllib.request.urlopen(req, timeout=5.0) as resp:
                    if resp.status == 200:
                        return
                    last_error = f"HTTP {resp.status}"
            except (urllib.error.URLError, TimeoutError, OSError) as exc:
                last_error = str(exc)
            time.sleep(1.0)

        logs = self._read_odoo_logs(tail=80)
        raise DockerStackError(
            f"Odoo did not become healthy at {health_url} within {timeout}s (last error: {last_error}).\n"
            f"Container logs tail:\n{logs}"
        )

    def _read_odoo_logs(self, tail: int = 100) -> str:
        proc = self._run_docker(
            ["logs", "--tail", str(tail), self.odoo_name],
            check=False,
            timeout=15.0,
        )
        return (proc.stdout or "") + (proc.stderr or "")

    def exec_psql(self, sql: str, db: str | None = None) -> str:
        """Execute SQL inside the ephemeral Postgres container via docker exec."""
        target_db = db or self.config.db_name
        proc = self._run_docker(
            ["exec", self.pg_name, "psql", "-U", "odoo", "-d", target_db, "-tAc", sql],
            timeout=30.0,
        )
        return proc.stdout

    def run_odoo_cli(
        self,
        args: Sequence[str],
        log_path: Path | None = None,
        timeout: float = 240.0,
    ) -> subprocess.CompletedProcess[str]:
        """Run a one-off Odoo CLI command against the ephemeral Postgres container."""
        self._assert_safe_names()
        cmd = [
            "docker",
            "run",
            "--rm",
            "--network",
            self.net_name,
            "-e",
            f"HOST={self.pg_name}",
            "-e",
            "USER=odoo",
            "-e",
            "PASSWORD=odoo",
            "-v",
            self._addon_mount_spec,
            self.config.odoo_image,
            "odoo",
            *args,
        ]
        if ADDONS_PATH_ARG not in args and not any(a.startswith("--addons-path") for a in args):
            cmd.append(ADDONS_PATH_ARG)

        proc = subprocess.run(
            cmd,
            text=True,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            timeout=timeout,
            check=False,
        )
        if log_path is not None:
            log_path.parent.mkdir(parents=True, exist_ok=True)
            log_path.write_text(proc.stdout or "", encoding="utf-8")
        return proc

    def is_running(self) -> bool:
        """Return True if the ephemeral Odoo container is currently running."""
        proc = self._run_docker(
            ["inspect", "-f", "{{.State.Running}}", self.odoo_name],
            check=False,
            timeout=10.0,
        )
        return proc.returncode == 0 and proc.stdout.strip().lower() == "true"

    def _remove_containers_and_network(self) -> None:
        self._assert_safe_names()
        self._run_docker(["rm", "-f", self.odoo_name, self.pg_name], check=False, timeout=30.0)
        self._run_docker(["network", "rm", self.net_name], check=False, timeout=30.0)

    def stop(self) -> None:
        """Save Odoo server logs to artifacts_dir and remove e2e_* containers & network."""
        with self._lock:
            if self._cleaned:
                return
            self._cleaned = True
            try:
                if self._started and self.config.artifacts_dir is not None:
                    try:
                        self.config.artifacts_dir.mkdir(parents=True, exist_ok=True)
                        logs_proc = self._run_docker(
                            ["logs", self.odoo_name], check=False, timeout=30.0
                        )
                        combined = (logs_proc.stdout or "") + (logs_proc.stderr or "")
                        if combined:
                            (self.config.artifacts_dir / "odoo-server.log").write_text(
                                combined, encoding="utf-8"
                            )
                    except Exception:
                        pass
                self._remove_containers_and_network()
            finally:
                self._restore_signal_handlers()
