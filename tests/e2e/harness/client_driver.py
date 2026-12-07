"""Desktop client process isolation & NDJSON UDS Automation Bridge driver."""

from __future__ import annotations

import asyncio
import atexit
from collections import deque
from concurrent.futures import Future
from dataclasses import dataclass, field
import inspect
import json
import os
from pathlib import Path
import shutil
import signal
import socket
import statistics
import subprocess
import threading
import time
from typing import Any, Callable, Mapping
from uuid import uuid4

from tests.e2e.harness.config import E2EConfig


class HeadlessDisplayUnavailableError(RuntimeError):
    """Raised when neither xvfb-run nor a reachable X11 DISPLAY is available."""


class AutomationProtocolError(RuntimeError):
    """Raised when the Automation Bridge returns a JSON-RPC protocol error."""

    def __init__(self, code: int | None, message: str, raw: dict[str, Any] | None = None) -> None:
        self.code = code
        self.message = message
        self.raw = raw or {}
        super().__init__(f"Automation protocol error ({code}): {message}")


class AutomationCommandError(RuntimeError):
    """Raised when commands.invoke returns ok=False."""

    def __init__(self, code: str | None, message: str, data: Any = None, raw: dict[str, Any] | None = None) -> None:
        self.code = code
        self.message = message
        self.data = data
        self.raw = raw or {}
        super().__init__(f"Automation command error [{code}]: {message}")


@dataclass
class ShutdownMetrics:
    exit_code: int
    elapsed_ms: float
    clean_exit: bool
    discovery_cleaned: bool
    timed_out: bool
    stderr_tail: str = ""


@dataclass
class ResponsivenessMetrics:
    probe_count: int
    max_latency_ms: float
    p95_latency_ms: float
    mean_latency_ms: float
    min_latency_ms: float
    error_count: int
    stalled_probes: int
    latencies_ms: list[float] = field(default_factory=list)


class AutomationBridgeClient:
    """Thread-safe NDJSON JSON-RPC 2.0 client over HackPDM's UDS Automation Bridge."""

    def __init__(
        self,
        socket_path: str | Path,
        token: str,
        client_name: str = "hackpdm-e2e",
        connect_timeout: float = 10.0,
    ) -> None:
        self.socket_path = str(socket_path)
        self.token = token
        self.client_name = client_name
        self.protocol_info: dict[str, Any] | None = None

        self._sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self._sock.settimeout(connect_timeout)
        self._sock.connect(self.socket_path)
        self._sock.settimeout(None)

        self._write_lock = threading.Lock()
        self._pending_lock = threading.Lock()
        self._pending: dict[str, Future[dict[str, Any]]] = {}
        self._null_responses: deque[dict[str, Any]] = deque()
        self._null_cond = threading.Condition()

        self._events: deque[dict[str, Any]] = deque(maxlen=5000)
        self._event_cond = threading.Condition()

        self._id_counter = 0
        self._id_lock = threading.Lock()
        self._closed = False
        self._reader_error: BaseException | None = None

        self._reader_thread = threading.Thread(
            target=self._reader_loop,
            name="AutomationBridgeReader",
            daemon=True,
        )
        self._reader_thread.start()

    def __enter__(self) -> "AutomationBridgeClient":
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.close()

    def _next_id(self) -> int:
        with self._id_lock:
            self._id_counter += 1
            return self._id_counter

    def _reader_loop(self) -> None:
        buf = bytearray()
        try:
            while not self._closed:
                chunk = self._sock.recv(65536)
                if not chunk:
                    break
                buf.extend(chunk)
                while True:
                    nl = buf.find(b"\n")
                    if nl < 0:
                        break
                    line_bytes = bytes(buf[:nl]).rstrip(b"\r")
                    del buf[: nl + 1]
                    if not line_bytes:
                        continue
                    self._dispatch_line(line_bytes.decode("utf-8", errors="replace"))
        except OSError as exc:
            if not self._closed:
                self._reader_error = exc
        except BaseException as exc:
            self._reader_error = exc
        finally:
            self._fail_pending(
                self._reader_error or ConnectionResetError("Automation bridge connection closed")
            )

    def _dispatch_line(self, line: str) -> None:
        try:
            msg = json.loads(line)
        except json.JSONDecodeError:
            return
        if not isinstance(msg, dict):
            return

        if msg.get("method") == "event" and "id" not in msg:
            params = msg.get("params")
            event_obj = params if isinstance(params, dict) else {"payload": params}
            with self._event_cond:
                self._events.append(event_obj)
                self._event_cond.notify_all()
            return

        if "id" in msg and msg["id"] is not None:
            key = json.dumps(msg["id"], separators=(",", ":"))
            with self._pending_lock:
                fut = self._pending.pop(key, None)
            if fut is not None and not fut.done():
                fut.set_result(msg)
            return

        if "id" in msg and msg["id"] is None:
            with self._null_cond:
                self._null_responses.append(msg)
                self._null_cond.notify_all()

    def _fail_pending(self, exc: BaseException) -> None:
        with self._pending_lock:
            pending = list(self._pending.values())
            self._pending.clear()
        for fut in pending:
            if not fut.done():
                fut.set_exception(exc)
        with self._event_cond:
            self._event_cond.notify_all()
        with self._null_cond:
            self._null_cond.notify_all()

    def _send_line(self, line_bytes: bytes) -> None:
        if self._closed:
            raise ConnectionError("AutomationBridgeClient is closed.")
        if not line_bytes.endswith(b"\n"):
            line_bytes += b"\n"
        with self._write_lock:
            self._sock.sendall(line_bytes)

    def _request_async(
        self,
        method: str,
        params: dict[str, Any] | None = None,
        req_id: int | str | None = None,
    ) -> tuple[int | str, Future[dict[str, Any]]]:
        actual_id = self._next_id() if req_id is None else req_id
        key = json.dumps(actual_id, separators=(",", ":"))
        fut: Future[dict[str, Any]] = Future()
        with self._pending_lock:
            if self._closed:
                raise ConnectionError("AutomationBridgeClient is closed.")
            self._pending[key] = fut

        payload: dict[str, Any] = {"jsonrpc": "2.0", "id": actual_id, "method": method}
        if params is not None:
            payload["params"] = params
        try:
            self._send_line(json.dumps(payload, separators=(",", ":")).encode("utf-8"))
        except BaseException:
            with self._pending_lock:
                self._pending.pop(key, None)
            raise
        return actual_id, fut

    def _request(
        self,
        method: str,
        params: dict[str, Any] | None = None,
        timeout: float = 15.0,
        req_id: int | str | None = None,
    ) -> Any:
        actual_id, fut = self._request_async(method, params, req_id=req_id)
        try:
            msg = fut.result(timeout=timeout)
        except BaseException:
            key = json.dumps(actual_id, separators=(",", ":"))
            with self._pending_lock:
                self._pending.pop(key, None)
            raise
        if "error" in msg and msg["error"] is not None:
            err = msg["error"]
            raise AutomationProtocolError(err.get("code"), err.get("message", "Unknown error"), msg)
        return msg.get("result")

    def initialize(
        self,
        client_name: str | None = None,
        token: str | None = None,
        timeout: float = 10.0,
    ) -> dict[str, Any]:
        result = self._request(
            "initialize",
            {
                "token": self.token if token is None else token,
                "clientName": client_name or self.client_name,
            },
            timeout=timeout,
        )
        if not isinstance(result, dict) or result.get("protocolVersion") != "1.0":
            raise AutomationProtocolError(
                None, f"Unexpected initialize response: {result!r}"
            )
        self.protocol_info = result
        return result

    def ping(self, timeout: float = 5.0) -> dict[str, Any]:
        result = self._request("ping", None, timeout=timeout)
        if not isinstance(result, dict) or not result.get("pong"):
            raise AutomationProtocolError(None, f"Unexpected ping response: {result!r}")
        return result

    def list_commands(
        self,
        category: str | None = None,
        search: str | None = None,
        timeout: float = 10.0,
    ) -> list[dict[str, Any]]:
        params: dict[str, Any] = {}
        if category is not None:
            params["category"] = category
        if search is not None:
            params["search"] = search
        result = self._request("commands.list", params or None, timeout=timeout)
        return list(result.get("commands", []))

    def call(
        self,
        method: str,
        params: dict[str, Any] | None = None,
        timeout: float = 15.0,
        raise_on_failure: bool = True,
    ) -> Any:
        invoke_params: dict[str, Any] = {
            "name": method,
            "arguments": params or {},
            "timeoutMs": max(1, int(timeout * 1000)),
        }
        result = self._request("commands.invoke", invoke_params, timeout=timeout + 5.0)
        if not isinstance(result, dict):
            raise AutomationProtocolError(None, f"Invalid commands.invoke result: {result!r}")
        if not result.get("ok"):
            if not raise_on_failure:
                return result
            err = result.get("error") or {}
            raise AutomationCommandError(
                err.get("code"),
                err.get("message", f"Command {method} failed"),
                err.get("data"),
                result,
            )
        return result.get("value") if raise_on_failure else result

    def call_async(
        self,
        method: str,
        params: dict[str, Any] | None = None,
        timeout: float = 30.0,
        req_id: int | str | None = None,
    ) -> tuple[int | str, Future[dict[str, Any]]]:
        """Dispatch commands.invoke asynchronously and return (req_id, Future)."""
        invoke_params: dict[str, Any] = {
            "name": method,
            "arguments": params or {},
            "timeoutMs": max(1, int(timeout * 1000)),
        }
        actual_id, raw_fut = self._request_async("commands.invoke", invoke_params, req_id=req_id)
        out_fut: Future[dict[str, Any]] = Future()

        def _unwrap(done_fut: Future[dict[str, Any]]) -> None:
            try:
                msg = done_fut.result()
                if "error" in msg and msg["error"] is not None:
                    err = msg["error"]
                    out_fut.set_exception(
                        AutomationProtocolError(
                            err.get("code"), err.get("message", "Unknown error"), msg
                        )
                    )
                else:
                    out_fut.set_result(msg.get("result") or {})
            except BaseException as exc:
                if not out_fut.done():
                    out_fut.set_exception(exc)

        raw_fut.add_done_callback(_unwrap)
        return actual_id, out_fut

    def cancel(self, request_id: int | str, timeout: float = 5.0) -> bool:
        result = self._request("$/cancelRequest", {"id": request_id}, timeout=timeout)
        return bool(isinstance(result, dict) and result.get("cancelled"))

    def subscribe(
        self,
        events: str | list[str] | tuple[str, ...] | None = None,
        timeout: float = 5.0,
    ) -> dict[str, Any]:
        params: dict[str, Any] = {}
        if isinstance(events, (list, tuple)):
            if len(events) > 1:
                raise ValueError(
                    f"AutomationBridgeServer only supports a single kindPrefix filter; got {len(events)} prefixes: {events!r}"
                )
            if len(events) == 1:
                prefix = events[0]
                if not isinstance(prefix, str):
                    raise ValueError(f"Event prefix must be a str, got {type(prefix).__name__!r}.")
                if prefix:
                    params["kindPrefix"] = prefix
        elif isinstance(events, str):
            if events:
                params["kindPrefix"] = events
        elif events is not None:
            raise ValueError(
                f"Unsupported events filter type {type(events).__name__!r}; expected str, single-element list/tuple, or None."
            )
        return self._request("events.subscribe", params or None, timeout=timeout)

    def unsubscribe(self, timeout: float = 5.0) -> dict[str, Any]:
        return self._request("events.unsubscribe", None, timeout=timeout)

    def wait_event(
        self,
        predicate: Callable[[dict[str, Any]], bool],
        timeout: float = 10.0,
    ) -> dict[str, Any]:
        deadline = time.monotonic() + timeout
        with self._event_cond:
            while True:
                for idx, ev in enumerate(self._events):
                    if predicate(ev):
                        del self._events[idx]
                        return ev
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise TimeoutError(f"Timed out after {timeout}s waiting for automation event.")
                if self._closed:
                    raise ConnectionError("AutomationBridgeClient closed while waiting for event.")
                self._event_cond.wait(timeout=remaining)

    def send_raw_request(
        self,
        payload: dict[str, Any] | str | bytes,
        expect_response: bool = True,
        timeout: float = 5.0,
    ) -> dict[str, Any] | None:
        """Send raw NDJSON line (for negative protocol / malformed payload tests)."""
        if isinstance(payload, dict):
            req_id = payload.get("id")
            raw_bytes = json.dumps(payload, separators=(",", ":")).encode("utf-8")
        elif isinstance(payload, str):
            req_id = None
            raw_bytes = payload.encode("utf-8")
        else:
            req_id = None
            raw_bytes = payload

        if not expect_response:
            self._send_line(raw_bytes)
            return None

        if req_id is not None:
            key = json.dumps(req_id, separators=(",", ":"))
            fut: Future[dict[str, Any]] = Future()
            with self._pending_lock:
                self._pending[key] = fut
            try:
                self._send_line(raw_bytes)
                return fut.result(timeout=timeout)
            finally:
                with self._pending_lock:
                    self._pending.pop(key, None)

        with self._null_cond:
            self._null_responses.clear()
        self._send_line(raw_bytes)
        deadline = time.monotonic() + timeout
        with self._null_cond:
            while not self._null_responses:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise TimeoutError(f"Timed out waiting for null-id response after {timeout}s.")
                if self._closed:
                    raise ConnectionError("Connection closed waiting for raw response.")
                self._null_cond.wait(timeout=remaining)
            return self._null_responses.popleft()

    def measure_ui_responsiveness(
        self,
        during_coro_or_fn: Callable[[], Any] | Any,
        probe_interval_s: float = 0.05,
        probe_method: str = "nav.current",
        stall_threshold_ms: float = 250.0,
    ) -> tuple[Any, ResponsivenessMetrics]:
        """Run a workload while probing UI thread / bridge latency continuously."""
        stop_flag = threading.Event()
        latencies: list[float] = []
        error_count = 0

        def _probe_loop() -> None:
            nonlocal error_count
            while not stop_flag.is_set():
                t0 = time.perf_counter()
                try:
                    if probe_method == "ping":
                        self.ping(timeout=5.0)
                    else:
                        res = self.call(probe_method, timeout=5.0, raise_on_failure=False)
                        if isinstance(res, dict) and not res.get("ok"):
                            error_count += 1
                except Exception:
                    error_count += 1
                latencies.append((time.perf_counter() - t0) * 1000.0)
                stop_flag.wait(probe_interval_s)

        probe_thread = threading.Thread(target=_probe_loop, name="UiStallProbe", daemon=True)
        probe_thread.start()
        try:
            if inspect.iscoroutine(during_coro_or_fn):
                result = asyncio.run(during_coro_or_fn)
            elif callable(during_coro_or_fn):
                val = during_coro_or_fn()
                result = asyncio.run(val) if inspect.iscoroutine(val) else val
            else:
                raise TypeError("during_coro_or_fn must be a callable or coroutine.")
        finally:
            stop_flag.set()
            probe_thread.join(timeout=5.0)

        if not latencies:
            return result, ResponsivenessMetrics(
                probe_count=0,
                max_latency_ms=0.0,
                p95_latency_ms=0.0,
                mean_latency_ms=0.0,
                min_latency_ms=0.0,
                error_count=error_count,
                stalled_probes=0,
                latencies_ms=[],
            )

        sorted_lat = sorted(latencies)
        p95_idx = min(len(sorted_lat) - 1, max(0, int(round(0.95 * (len(sorted_lat) - 1)))))
        stalled = sum(1 for ms in latencies if ms > stall_threshold_ms)
        return result, ResponsivenessMetrics(
            probe_count=len(latencies),
            max_latency_ms=max(latencies),
            p95_latency_ms=sorted_lat[p95_idx],
            mean_latency_ms=statistics.fmean(latencies),
            min_latency_ms=min(latencies),
            error_count=error_count,
            stalled_probes=stalled,
            latencies_ms=latencies,
        )

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        try:
            self._sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        try:
            self._sock.close()
        except OSError:
            pass
        if self._reader_thread.is_alive() and threading.current_thread() is not self._reader_thread:
            self._reader_thread.join(timeout=2.0)


def check_display_available(config: E2EConfig) -> tuple[str, str | None]:
    """Determine how the Desktop client should acquire an X11 display.

    Returns ``("xvfb", None)`` or ``("x11", display_str)``.
    Raises ``HeadlessDisplayUnavailableError`` when neither xvfb-run nor a reachable DISPLAY exists.
    """
    xvfb_bin = shutil.which("xvfb-run")
    if xvfb_bin and (config.prefer_xvfb or not config.display):
        return ("xvfb", None)

    if config.display:
        xdpy = shutil.which("xdpyinfo")
        if xdpy is not None:
            env = dict(os.environ)
            env["DISPLAY"] = config.display
            probe = subprocess.run(
                [xdpy, "-display", config.display],
                env=env,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=5.0,
                check=False,
            )
            if probe.returncode == 0:
                return ("x11", config.display)
        elif Path(f"/tmp/.X11-unix/X{config.display.lstrip(':').split('.')[0]}").exists():
            return ("x11", config.display)

    if xvfb_bin:
        return ("xvfb", None)

    raise HeadlessDisplayUnavailableError(
        f"No xvfb-run installed and X11 DISPLAY={config.display!r} is unreachable."
    )


def ensure_client_built(config: E2EConfig) -> Path:
    """Build Src/HackPDM (net10.0-desktop) unless skip_client_build or custom client_bin exists."""
    target_bin = config.resolved_client_bin
    if config.skip_client_build:
        if not target_bin.is_file():
            raise FileNotFoundError(
                f"skip_client_build=True but client binary was not found at {target_bin}"
            )
        return target_bin

    if config.client_bin is not None and target_bin.is_file():
        return target_bin

    config.artifacts_dir.mkdir(parents=True, exist_ok=True)
    build_log = config.artifacts_dir / "client-build.log"
    env = dict(os.environ)
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_NOLOGO"] = "1"
    cmd = [
        "dotnet",
        "build",
        str(config.client_csproj),
        "-f",
        "net10.0-desktop",
        "-p:Platform=x64",
        "-c",
        "Debug",
        "-nologo",
    ]
    proc = subprocess.run(
        cmd,
        cwd=str(config.repo_root),
        env=env,
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        timeout=300.0,
        check=False,
    )
    build_log.write_text(proc.stdout or "", encoding="utf-8")
    if proc.returncode != 0 or not target_bin.is_file():
        tail = "\n".join((proc.stdout or "").splitlines()[-60:])
        raise RuntimeError(
            f"dotnet build failed (rc={proc.returncode}). Log: {build_log}\n{tail}"
        )
    return target_bin


class DesktopClientProcess:
    """Isolated lifecycle wrapper around the HackPDM net10.0-desktop process."""

    def __init__(
        self,
        config: E2EConfig,
        isolated_home: Path | None = None,
        no_destructive: bool = False,
        read_only: bool = False,
        deny: str | None = None,
        extra_env: Mapping[str, str] | None = None,
    ) -> None:
        self.config = config
        self.run_tag = uuid4().hex[:8]
        self.isolated_home = (
            Path(isolated_home).resolve()
            if isolated_home is not None
            else (self.config.artifacts_dir / f"client_{self.run_tag}").resolve()
        )
        self.home_dir = self.isolated_home / "home"
        self.config_dir = self.isolated_home / "config"
        self.data_dir = self.isolated_home / "data"
        self.vault_dir = self.isolated_home / "vault"
        self.tmp_dir = self.isolated_home / "tmp"
        self.pipe_name = f"e2e-hackpdm-{self.run_tag}"
        self.no_destructive = no_destructive
        self.read_only = read_only
        self.deny = deny
        self.extra_env = dict(extra_env or {})

        self.log_path = self.config.artifacts_dir / f"client_{self.run_tag}.log"
        self._proc: subprocess.Popen[bytes] | None = None
        self._log_file = None
        self._bridge: AutomationBridgeClient | None = None
        self._discovery_info: dict[str, Any] | None = None
        self._pre_existing_window_ids: set[str] = set()
        self._atexit_registered = False

    def __enter__(self) -> AutomationBridgeClient:
        return self.start()

    def __exit__(self, exc_type, exc, tb) -> None:
        self.stop()

    def _prepare_dirs(self) -> None:
        for d in (
            self.config.artifacts_dir,
            self.isolated_home,
            self.home_dir,
            self.config_dir,
            self.data_dir,
            self.vault_dir,
            self.tmp_dir,
        ):
            d.mkdir(parents=True, exist_ok=True)

    def _build_env(self, display_mode: str, display_value: str | None) -> dict[str, str]:
        env = dict(os.environ)
        env.update(
            {
                "HOME": str(self.home_dir),
                "XDG_CONFIG_HOME": str(self.config_dir),
                "XDG_DATA_HOME": str(self.data_dir),
                "HACKPDM_CONFIG_DIR": str(self.config_dir),
                "HACKPDM_DATA_DIR": str(self.data_dir),
                "HACKPDM_CREDENTIAL_STORE": "file",
                "HACKPDM_AUTOMATION": "1",
                "HACKPDM_AUTOMATION_PIPE": self.pipe_name,
                "HACKPDM_X11_RENDERER": "software",
                "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                "DOTNET_NOLOGO": "1",
            }
        )
        # Linux AF_UNIX sun_path has a 108-byte ceiling; CoreFxPipe_<pipe> is 31 chars.
        # Only override TMPDIR if the resulting socket path stays safely under 104 bytes;
        # otherwise, if the caller's existing TMPDIR would also yield >= 104 bytes, force /tmp.
        pipe_filename = f"CoreFxPipe_{self.pipe_name}"
        candidate_sock_len = len(str(self.tmp_dir / pipe_filename))
        if candidate_sock_len < 104:
            env["TMPDIR"] = str(self.tmp_dir)
        else:
            existing_tmpdir = env.get("TMPDIR")
            if existing_tmpdir and len(str(Path(existing_tmpdir) / pipe_filename)) >= 104:
                env["TMPDIR"] = "/tmp"

        if self.no_destructive:
            env["HACKPDM_AUTOMATION_NO_DESTRUCTIVE"] = "1"
        if self.read_only:
            env["HACKPDM_AUTOMATION_READONLY"] = "1"
        if self.deny:
            env["HACKPDM_AUTOMATION_DENY"] = self.deny
        if display_mode == "x11" and display_value:
            env["DISPLAY"] = display_value
        env.update(self.extra_env)
        return env

    def start(self, timeout: float = 45.0, auto_initialize: bool = True) -> AutomationBridgeClient:
        """Launch HackPDM in isolated directories and connect over the Automation Bridge."""
        display_mode, display_value = check_display_available(self.config)
        client_bin = ensure_client_built(self.config)
        self._prepare_dirs()

        env = self._build_env(display_mode, display_value)
        if display_mode == "xvfb":
            cmd = [
                "xvfb-run",
                "-a",
                "-s",
                "-screen 0 1600x1000x24",
                "dotnet",
                str(client_bin),
            ]
        else:
            cmd = ["dotnet", str(client_bin)]

        self._pre_existing_window_ids = self._list_wmctrl_window_ids()
        self._log_file = open(self.log_path, "wb")
        self._proc = subprocess.Popen(
            cmd,
            cwd=str(self.config.repo_root),
            env=env,
            stdout=self._log_file,
            stderr=subprocess.STDOUT,
            start_new_session=True,
        )
        if not self._atexit_registered:
            atexit.register(self._atexit_stop)
            self._atexit_registered = True

        info = self._wait_for_discovery(timeout=timeout)
        self._discovery_info = info
        sock_path = info.get("unixSocketPath")
        token = info.get("token")
        if not sock_path or not token:
            raise RuntimeError(f"Automation discovery file missing unixSocketPath/token: {info}")

        bridge = AutomationBridgeClient(sock_path, token)
        self._bridge = bridge
        if auto_initialize:
            bridge.initialize()
        return bridge

    def _wait_for_discovery(self, timeout: float = 45.0) -> dict[str, Any]:
        auto_dir = self.data_dir / "automation"
        deadline = time.monotonic() + timeout
        last_err = ""
        while time.monotonic() < deadline:
            if self._proc is not None and self._proc.poll() is not None:
                tail = self._read_log_tail(60)
                raise RuntimeError(
                    f"HackPDM client exited prematurely with code {self._proc.returncode}.\nLog ({self.log_path}):\n{tail}"
                )
            if auto_dir.is_dir():
                for candidate in sorted(auto_dir.glob("bridge-*.json")):
                    try:
                        raw = candidate.read_text(encoding="utf-8")
                        data = json.loads(raw)
                        sock = data.get("unixSocketPath")
                        if sock and Path(sock).exists():
                            return data
                    except Exception as exc:
                        last_err = str(exc)
            time.sleep(0.15)
        tail = self._read_log_tail(60)
        raise TimeoutError(
            f"Timed out after {timeout}s waiting for automation bridge discovery in {auto_dir} ({last_err}).\n"
            f"Client log tail:\n{tail}"
        )

    def _read_log_tail(self, lines: int = 50) -> str:
        try:
            text = self.log_path.read_text(encoding="utf-8", errors="replace")
            return "\n".join(text.splitlines()[-lines:])
        except OSError:
            return ""

    def _atexit_stop(self) -> None:
        if self._proc is not None and self._proc.poll() is None:
            try:
                self.stop(timeout=5.0)
            except Exception:
                pass

    def _list_wmctrl_window_ids(self) -> set[str]:
        wmctrl = shutil.which("wmctrl")
        if wmctrl is None:
            return set()
        env = dict(os.environ)
        if self.config.display:
            env["DISPLAY"] = self.config.display
        probe = subprocess.run(
            [wmctrl, "-lp"],
            env=env,
            text=True,
            capture_output=True,
            timeout=3.0,
            check=False,
        )
        if probe.returncode != 0:
            return set()
        ids: set[str] = set()
        for line in probe.stdout.splitlines():
            parts = line.split(None, 4)
            if parts:
                ids.add(parts[0])
        return ids

    def _try_wm_close(self, known_titles: set[str] | None = None) -> bool:
        """Send WM_DELETE_WINDOW via wmctrl to exercise Window_Closed cleanly on X11."""
        wmctrl = shutil.which("wmctrl")
        if wmctrl is None or not self._discovery_info:
            return False
        app_pid = self._discovery_info.get("pid")
        if not isinstance(app_pid, int):
            return False
        env = dict(os.environ)
        if self.config.display:
            env["DISPLAY"] = self.config.display
        probe = subprocess.run(
            [wmctrl, "-lp"],
            env=env,
            text=True,
            capture_output=True,
            timeout=3.0,
            check=False,
        )
        if probe.returncode != 0:
            return False

        title_candidates = set(known_titles or ())
        title_candidates.update(
            {"HackPDM", "Profile Manager", "File Manager", "Dependency Graph", "Settings", "Configuration"}
        )

        matched_ids: list[str] = []
        for line in probe.stdout.splitlines():
            parts = line.split(None, 4)
            if len(parts) < 5:
                continue
            win_id, _, pid_str, _, title = parts
            win_pid = int(pid_str) if pid_str.isdigit() else -1
            if win_pid == app_pid:
                matched_ids.append(win_id)
            elif win_pid == 0 and win_id not in self._pre_existing_window_ids:
                if any(title == t or title.startswith(t) for t in title_candidates):
                    matched_ids.append(win_id)

        closed_any = False
        for win_id in matched_ids:
            rc = subprocess.run(
                [wmctrl, "-ic", win_id],
                env=env,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=3.0,
                check=False,
            )
            if rc.returncode == 0:
                closed_any = True
        return closed_any

    def stop(self, timeout: float = 10.0, prefer_wm_close: bool = True) -> ShutdownMetrics:
        """Gracefully close HackPDM, verify discovery cleanup, and return ShutdownMetrics."""
        t0 = time.perf_counter()
        known_titles: set[str] = set()
        if self._bridge is not None:
            if prefer_wm_close:
                try:
                    nav_state = self._bridge.call("nav.current", timeout=2.0, raise_on_failure=False)
                    if isinstance(nav_state, dict) and nav_state.get("ok"):
                        val = nav_state.get("value") or {}
                        for win in val.get("windows") or []:
                            if isinstance(win, dict) and win.get("title"):
                                known_titles.add(str(win["title"]))
                except Exception:
                    pass
            try:
                self._bridge.close()
            except Exception:
                pass
            self._bridge = None

        exit_code = 0
        timed_out = False
        if self._proc is not None:
            if self._proc.poll() is None:
                wm_sent = False
                if prefer_wm_close:
                    try:
                        wm_sent = self._try_wm_close(known_titles)
                    except Exception:
                        wm_sent = False

                if wm_sent:
                    try:
                        exit_code = self._proc.wait(timeout=min(timeout, 8.0))
                    except subprocess.TimeoutExpired:
                        wm_sent = False

                if self._proc.poll() is None:
                    try:
                        os.killpg(self._proc.pid, signal.SIGTERM)
                    except ProcessLookupError:
                        pass
                    except OSError:
                        self._proc.terminate()
                    try:
                        remaining = max(1.0, timeout - (time.perf_counter() - t0))
                        exit_code = self._proc.wait(timeout=remaining)
                    except subprocess.TimeoutExpired:
                        timed_out = True
                        try:
                            os.killpg(self._proc.pid, signal.SIGKILL)
                        except OSError:
                            self._proc.kill()
                        exit_code = self._proc.wait(timeout=5.0)
            else:
                exit_code = self._proc.returncode

        elapsed_ms = (time.perf_counter() - t0) * 1000.0
        if self._log_file is not None:
            try:
                self._log_file.close()
            except Exception:
                pass
            self._log_file = None

        auto_dir = self.data_dir / "automation"
        leftover_discovery = list(auto_dir.glob("bridge-*.json")) if auto_dir.is_dir() else []
        discovery_cleaned = len(leftover_discovery) == 0

        # Clean up UDS socket file if leftover after SIGTERM/SIGKILL.
        if self._discovery_info and self._discovery_info.get("unixSocketPath"):
            sock_path = Path(self._discovery_info["unixSocketPath"])
            if sock_path.exists():
                try:
                    sock_path.unlink()
                except OSError:
                    pass

        clean_exit = (not timed_out) and (exit_code in (0, -signal.SIGTERM))
        return ShutdownMetrics(
            exit_code=exit_code,
            elapsed_ms=elapsed_ms,
            clean_exit=clean_exit,
            discovery_cleaned=discovery_cleaned,
            timed_out=timed_out,
            stderr_tail=self._read_log_tail(30),
        )
