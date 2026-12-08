"""Desktop client process isolation & NDJSON UDS Automation Bridge driver."""

from __future__ import annotations

import asyncio
import atexit
from collections import deque
from concurrent.futures import Future
from contextlib import suppress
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
from typing import Any, Callable, Iterable, Mapping
from uuid import uuid4

from tests.e2e.harness.config import E2EConfig


DEFAULT_KNOWN_WINDOW_TITLES = frozenset(
    {"HackPDM", "Profile Manager", "File Manager", "Dependency Graph", "Settings", "Configuration"}
)


def wait_until(
    predicate: Callable[[], Any],
    timeout: float = 15.0,
    interval: float = 0.15,
    desc: str = "condition",
) -> Any:
    """Poll ``predicate()`` until it returns a truthy value or raises TimeoutError."""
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


def _json_key(req_id: Any) -> str:
    return json.dumps(req_id, separators=(",", ":"))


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

    def __init__(
        self, code: str | None, message: str, data: Any = None, raw: dict[str, Any] | None = None
    ) -> None:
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
            target=self._reader_loop, name="AutomationBridgeReader", daemon=True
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
                while (nl := buf.find(b"\n")) >= 0:
                    line_bytes = bytes(buf[:nl]).rstrip(b"\r")
                    del buf[: nl + 1]
                    if line_bytes:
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

        if "id" not in msg:
            return
        if msg["id"] is not None:
            with self._pending_lock:
                fut = self._pending.pop(_json_key(msg["id"]), None)
            if fut is not None and not fut.done():
                fut.set_result(msg)
        else:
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
        for cond in (self._event_cond, self._null_cond):
            with cond:
                cond.notify_all()

    def _send_line(self, line_bytes: bytes) -> None:
        if self._closed:
            raise ConnectionError("AutomationBridgeClient is closed.")
        if not line_bytes.endswith(b"\n"):
            line_bytes += b"\n"
        with self._write_lock:
            self._sock.sendall(line_bytes)

    def _register_and_send(self, key: str, raw_bytes: bytes) -> Future[dict[str, Any]]:
        fut: Future[dict[str, Any]] = Future()
        with self._pending_lock:
            if self._closed:
                raise ConnectionError("AutomationBridgeClient is closed.")
            self._pending[key] = fut
        try:
            self._send_line(raw_bytes)
        except BaseException:
            with self._pending_lock:
                self._pending.pop(key, None)
            raise
        return fut

    def _wait_cond(
        self,
        cond: threading.Condition,
        pop_fn: Callable[[], dict[str, Any] | None],
        timeout: float,
        timeout_msg: str,
        closed_msg: str,
    ) -> dict[str, Any]:
        deadline = time.monotonic() + timeout
        with cond:
            while True:
                item = pop_fn()
                if item is not None:
                    return item
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise TimeoutError(timeout_msg)
                if self._closed:
                    raise ConnectionError(closed_msg)
                cond.wait(timeout=remaining)

    @staticmethod
    def _protocol_error(msg: dict[str, Any]) -> AutomationProtocolError | None:
        err = msg.get("error")
        if err is None:
            return None
        return AutomationProtocolError(err.get("code"), err.get("message", "Unknown error"), msg)

    @staticmethod
    def _invoke_params(method: str, params: dict[str, Any] | None, timeout: float) -> dict[str, Any]:
        return {"name": method, "arguments": params or {}, "timeoutMs": max(1, int(timeout * 1000))}

    def _build_request(
        self, method: str, params: dict[str, Any] | None = None, req_id: int | str | None = None
    ) -> tuple[int | str, str, bytes]:
        actual_id = self._next_id() if req_id is None else req_id
        payload: dict[str, Any] = {"jsonrpc": "2.0", "id": actual_id, "method": method}
        if params is not None:
            payload["params"] = params
        return actual_id, _json_key(actual_id), json.dumps(payload, separators=(",", ":")).encode("utf-8")

    def _request_async(
        self, method: str, params: dict[str, Any] | None = None, req_id: int | str | None = None
    ) -> tuple[int | str, Future[dict[str, Any]]]:
        actual_id, key, raw = self._build_request(method, params, req_id)
        return actual_id, self._register_and_send(key, raw)

    def _send_and_wait(self, key: str, raw_bytes: bytes, timeout: float) -> dict[str, Any]:
        fut = self._register_and_send(key, raw_bytes)
        try:
            return fut.result(timeout=timeout)
        finally:
            with self._pending_lock:
                self._pending.pop(key, None)

    def _request(
        self, method: str, params: dict[str, Any] | None = None,
        timeout: float = 15.0, req_id: int | str | None = None,
    ) -> Any:
        _, key, raw = self._build_request(method, params, req_id)
        msg = self._send_and_wait(key, raw, timeout)
        err = self._protocol_error(msg)
        if err is not None:
            raise err
        return msg.get("result")

    def initialize(
        self, client_name: str | None = None, token: str | None = None, timeout: float = 10.0
    ) -> dict[str, Any]:
        result = self._request(
            "initialize",
            {"token": self.token if token is None else token, "clientName": client_name or self.client_name},
            timeout=timeout,
        )
        if not isinstance(result, dict) or result.get("protocolVersion") != "1.0":
            raise AutomationProtocolError(None, f"Unexpected initialize response: {result!r}")
        self.protocol_info = result
        return result

    def ping(self, timeout: float = 5.0) -> dict[str, Any]:
        result = self._request("ping", None, timeout=timeout)
        if not isinstance(result, dict) or not result.get("pong"):
            raise AutomationProtocolError(None, f"Unexpected ping response: {result!r}")
        return result

    def list_commands(
        self, category: str | None = None, search: str | None = None, timeout: float = 10.0
    ) -> list[dict[str, Any]]:
        params = {k: v for k, v in (("category", category), ("search", search)) if v is not None}
        return list(self._request("commands.list", params or None, timeout=timeout).get("commands", []))

    def call(
        self,
        method: str,
        params: dict[str, Any] | None = None,
        timeout: float = 15.0,
        raise_on_failure: bool = True,
    ) -> Any:
        result = self._request(
            "commands.invoke", self._invoke_params(method, params, timeout), timeout=timeout + 5.0
        )
        if not isinstance(result, dict):
            raise AutomationProtocolError(None, f"Invalid commands.invoke result: {result!r}")
        if not result.get("ok"):
            if not raise_on_failure:
                return result
            err = result.get("error") or {}
            raise AutomationCommandError(
                err.get("code"), err.get("message", f"Command {method} failed"), err.get("data"), result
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
        actual_id, raw_fut = self._request_async(
            "commands.invoke", self._invoke_params(method, params, timeout), req_id=req_id
        )
        out_fut: Future[dict[str, Any]] = Future()

        def _unwrap(done_fut: Future[dict[str, Any]]) -> None:
            try:
                msg = done_fut.result()
                err = self._protocol_error(msg)
                if err is not None:
                    out_fut.set_exception(err)
                else:
                    out_fut.set_result(msg.get("result") or {})
            except BaseException as exc:
                if not out_fut.done():
                    out_fut.set_exception(exc)

        raw_fut.add_done_callback(_unwrap)
        return actual_id, out_fut

    def vm_get(self, vm: str, prop: str, timeout: float = 15.0, **extra: Any) -> Any:
        return self.call("vm.get", {"vm": vm, "property": prop, **extra}, timeout=timeout)

    def vm_set(self, vm: str, prop: str, value: Any, timeout: float = 15.0) -> Any:
        return self.call("vm.set", {"vm": vm, "property": prop, "value": value}, timeout=timeout)

    def vm_call(
        self, vm: str, method: str, args: list[Any] | None = None, timeout: float = 15.0
    ) -> Any:
        payload: dict[str, Any] = {"vm": vm, "method": method, **({"args": args} if args is not None else {})}
        return self.call("vm.call", payload, timeout=timeout)

    def vm_invoke(
        self,
        vm: str,
        command: str,
        *,
        wait: bool = True,
        parameter: Any = None,
        dialogs: str | None = None,
        timeout: float = 15.0,
    ) -> Any:
        payload: dict[str, Any] = {
            "vm": vm,
            "command": command,
            "wait": wait,
            **({"parameter": parameter} if parameter is not None else {}),
            **({"dialogs": dialogs} if dialogs is not None else {}),
        }
        return self.call("vm.invoke", payload, timeout=timeout)

    def wait_vms(self, vm_keys: Iterable[str], timeout: float = 10.0, desc: str | None = None) -> None:
        required = set(vm_keys)
        wait_until(
            lambda: required.issubset({v.get("key") for v in self.call("vm.list")}),
            timeout=timeout,
            desc=desc or f"{', '.join(sorted(required))} active",
        )

    def wait_vm(self, vm_key: str, timeout: float = 10.0, desc: str | None = None) -> None:
        self.wait_vms((vm_key,), timeout=timeout, desc=desc or f"{vm_key} active")

    def cancel(self, request_id: int | str, timeout: float = 5.0) -> bool:
        result = self._request("$/cancelRequest", {"id": request_id}, timeout=timeout)
        return bool(isinstance(result, dict) and result.get("cancelled"))

    def subscribe(
        self, events: str | list[str] | tuple[str, ...] | None = None, timeout: float = 5.0
    ) -> dict[str, Any]:
        if isinstance(events, (list, tuple)):
            if len(events) > 1:
                raise ValueError(
                    "AutomationBridgeServer only supports a single kindPrefix filter; "
                    f"got {len(events)} prefixes: {events!r}"
                )
            events = events[0] if events else None
        if events is not None and not isinstance(events, str):
            raise ValueError(
                f"Unsupported events filter type {type(events).__name__!r}; "
                "expected str, single-element list/tuple, or None."
            )
        return self._request("events.subscribe", {"kindPrefix": events} if events else None, timeout=timeout)

    def unsubscribe(self, timeout: float = 5.0) -> dict[str, Any]:
        return self._request("events.unsubscribe", None, timeout=timeout)

    def wait_event(
        self, predicate: Callable[[dict[str, Any]], bool], timeout: float = 10.0
    ) -> dict[str, Any]:
        def _pop() -> dict[str, Any] | None:
            for idx, ev in enumerate(self._events):
                if predicate(ev):
                    del self._events[idx]
                    return ev
            return None

        return self._wait_cond(
            self._event_cond,
            _pop,
            timeout,
            f"Timed out after {timeout}s waiting for automation event.",
            "AutomationBridgeClient closed while waiting for event.",
        )

    def send_raw_request(
        self, payload: dict[str, Any] | str | bytes, expect_response: bool = True, timeout: float = 5.0
    ) -> dict[str, Any] | None:
        """Send raw NDJSON line (for negative protocol / malformed payload tests)."""
        if isinstance(payload, dict):
            req_id = payload.get("id")
            raw_bytes = json.dumps(payload, separators=(",", ":")).encode("utf-8")
        else:
            req_id = None
            raw_bytes = payload.encode("utf-8") if isinstance(payload, str) else payload

        if not expect_response:
            self._send_line(raw_bytes)
            return None

        if req_id is not None:
            return self._send_and_wait(_json_key(req_id), raw_bytes, timeout)

        with self._null_cond:
            self._null_responses.clear()
        self._send_line(raw_bytes)
        return self._wait_cond(
            self._null_cond,
            lambda: self._null_responses.popleft() if self._null_responses else None,
            timeout,
            f"Timed out waiting for null-id response after {timeout}s.",
            "Connection closed waiting for raw response.",
        )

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
            return result, ResponsivenessMetrics(0, 0.0, 0.0, 0.0, 0.0, error_count, 0, [])
        sorted_lat = sorted(latencies)
        p95_idx = min(len(sorted_lat) - 1, max(0, int(round(0.95 * (len(sorted_lat) - 1)))))
        return result, ResponsivenessMetrics(
            probe_count=len(latencies),
            max_latency_ms=max(latencies),
            p95_latency_ms=sorted_lat[p95_idx],
            mean_latency_ms=statistics.fmean(latencies),
            min_latency_ms=min(latencies),
            error_count=error_count,
            stalled_probes=sum(1 for ms in latencies if ms > stall_threshold_ms),
            latencies_ms=latencies,
        )

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        with suppress(OSError):
            self._sock.shutdown(socket.SHUT_RDWR)
        with suppress(OSError):
            self._sock.close()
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
            probe = subprocess.run(
                [xdpy, "-display", config.display],
                env={**os.environ, "DISPLAY": config.display},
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
    cmd = [
        "dotnet", "build", str(config.client_csproj),
        "-f", "net10.0-desktop", "-p:Platform=x64", "-c", "Debug", "-nologo",
    ]
    proc = subprocess.run(
        cmd,
        cwd=str(config.repo_root),
        env={**os.environ, "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"},
        text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=300.0, check=False,
    )
    build_log.write_text(proc.stdout or "", encoding="utf-8")
    if proc.returncode != 0 or not target_bin.is_file():
        tail = "\n".join((proc.stdout or "").splitlines()[-60:])
        raise RuntimeError(f"dotnet build failed (rc={proc.returncode}). Log: {build_log}\n{tail}")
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
            self.config.artifacts_dir, self.isolated_home, self.home_dir,
            self.config_dir, self.data_dir, self.vault_dir, self.tmp_dir,
        ):
            d.mkdir(parents=True, exist_ok=True)

    def _build_env(self, display_mode: str, display_value: str | None) -> dict[str, str]:
        env = {
            **os.environ,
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
        # Linux AF_UNIX sun_path has a 108-byte ceiling; keep CoreFxPipe_<pipe> safely under 104 bytes.
        pipe_filename = f"CoreFxPipe_{self.pipe_name}"
        if len(str(self.tmp_dir / pipe_filename)) < 104:
            env["TMPDIR"] = str(self.tmp_dir)
        elif env.get("TMPDIR") and len(str(Path(env["TMPDIR"]) / pipe_filename)) >= 104:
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
        cmd = (
            ["xvfb-run", "-a", "-s", "-screen 0 1600x1000x24", "dotnet", str(client_bin)]
            if display_mode == "xvfb"
            else ["dotnet", str(client_bin)]
        )
        self._pre_existing_window_ids = {win_id for win_id, _, _ in self._list_wmctrl_windows()}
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

        self._bridge = AutomationBridgeClient(sock_path, token)
        if auto_initialize:
            self._bridge.initialize()
        return self._bridge

    def _wait_for_discovery(self, timeout: float = 45.0) -> dict[str, Any]:
        auto_dir = self.data_dir / "automation"
        deadline = time.monotonic() + timeout
        last_err = ""
        while time.monotonic() < deadline:
            if self._proc is not None and self._proc.poll() is not None:
                raise RuntimeError(
                    f"HackPDM client exited prematurely with code {self._proc.returncode}.\n"
                    f"Log ({self.log_path}):\n{self._read_log_tail(60)}"
                )
            if auto_dir.is_dir():
                for candidate in sorted(auto_dir.glob("bridge-*.json")):
                    try:
                        data = json.loads(candidate.read_text(encoding="utf-8"))
                        sock = data.get("unixSocketPath")
                        if sock and Path(sock).exists():
                            return data
                    except Exception as exc:
                        last_err = str(exc)
            time.sleep(0.15)
        raise TimeoutError(
            f"Timed out after {timeout}s waiting for automation bridge discovery in {auto_dir} ({last_err}).\n"
            f"Client log tail:\n{self._read_log_tail(60)}"
        )

    def _read_log_tail(self, lines: int = 50) -> str:
        try:
            return "\n".join(self.log_path.read_text(encoding="utf-8", errors="replace").splitlines()[-lines:])
        except OSError:
            return ""

    def _atexit_stop(self) -> None:
        if self._proc is not None and self._proc.poll() is None:
            with suppress(Exception):
                self.stop(timeout=5.0)

    def _run_x11_tool(
        self, tool: str, args: list[str], timeout: float = 5.0
    ) -> subprocess.CompletedProcess[str] | None:
        binary = shutil.which(tool)
        if binary is None:
            return None
        env = {**os.environ, "DISPLAY": self.config.display} if self.config.display else dict(os.environ)
        return subprocess.run(
            [binary, *args], env=env, text=True, capture_output=True, timeout=timeout, check=False
        )

    def _list_wmctrl_windows(self, timeout: float = 3.0) -> list[tuple[str, int, str]]:
        probe = self._run_x11_tool("wmctrl", ["-lp"], timeout=timeout)
        if probe is None or probe.returncode != 0:
            return []
        windows: list[tuple[str, int, str]] = []
        for line in probe.stdout.splitlines():
            parts = line.split(None, 4)
            if len(parts) >= 5:
                windows.append((parts[0], int(parts[2]) if parts[2].isdigit() else -1, parts[4]))
            elif parts:
                windows.append((parts[0], -1, ""))
        return windows

    def _matching_x11_windows(
        self,
        title_prefixes: Iterable[str],
        *,
        app_pid: int | None,
        match_pid_any_title: bool,
        timeout: float,
    ) -> list[str]:
        prefixes = tuple(title_prefixes)
        matched: list[str] = []
        for win_id, win_pid, title in self._list_wmctrl_windows(timeout=timeout):
            title_ok = any(title == t or title.startswith(t) for t in prefixes)
            pid_ok = isinstance(app_pid, int) and win_pid == app_pid
            unowned_ok = win_pid == 0 and win_id not in self._pre_existing_window_ids
            if (match_pid_any_title and pid_ok) or (title_ok and (pid_ok or unowned_ok)):
                matched.append(win_id)
        return matched

    def find_x11_window(self, title_prefix: str) -> str | None:
        """Return X11 window id (hex string) owned by this process matching ``title_prefix``."""
        pid = (self._discovery_info or {}).get("pid")
        app_pid = pid if isinstance(pid, int) else (self._proc.pid if self._proc is not None else None)
        hits = self._matching_x11_windows(
            (title_prefix,), app_pid=app_pid, match_pid_any_title=False, timeout=5.0
        )
        return hits[0] if hits else None

    def resize_x11_window(self, win_id: str, width: int, height: int) -> bool:
        self._run_x11_tool("wmctrl", ["-i", "-r", win_id, "-b", "remove,maximized_vert,maximized_horz"])
        res = self._run_x11_tool("wmctrl", ["-i", "-r", win_id, "-e", f"0,-1,-1,{int(width)},{int(height)}"])
        return res is not None and res.returncode == 0

    def get_x11_window_props(self, win_id: str, *prop_names: str) -> str:
        res = self._run_x11_tool("xprop", ["-id", win_id, *prop_names])
        return res.stdout if (res is not None and res.returncode == 0) else ""

    def _try_wm_close(self, known_titles: set[str] | None = None) -> bool:
        """Send WM_DELETE_WINDOW via wmctrl to exercise Window_Closed cleanly on X11."""
        app_pid = (self._discovery_info or {}).get("pid")
        if not isinstance(app_pid, int):
            return False
        matched = self._matching_x11_windows(
            set(known_titles or ()) | DEFAULT_KNOWN_WINDOW_TITLES,
            app_pid=app_pid,
            match_pid_any_title=True,
            timeout=3.0,
        )
        closed_any = False
        for win_id in matched:
            res = self._run_x11_tool("wmctrl", ["-ic", win_id], timeout=3.0)
            if res is not None and res.returncode == 0:
                closed_any = True
        return closed_any

    def _close_bridge_and_collect_titles(self, prefer_wm_close: bool) -> set[str]:
        known_titles: set[str] = set()
        if self._bridge is None:
            return known_titles
        if prefer_wm_close:
            with suppress(Exception):
                nav_state = self._bridge.call("nav.current", timeout=2.0, raise_on_failure=False)
                if isinstance(nav_state, dict) and nav_state.get("ok"):
                    for win in (nav_state.get("value") or {}).get("windows") or []:
                        if isinstance(win, dict) and win.get("title"):
                            known_titles.add(str(win["title"]))
        with suppress(Exception):
            self._bridge.close()
        self._bridge = None
        return known_titles

    def _signal_proc(self, sig: int) -> None:
        assert self._proc is not None
        try:
            os.killpg(self._proc.pid, sig)
        except ProcessLookupError:
            pass
        except OSError:
            self._proc.kill() if sig == signal.SIGKILL else self._proc.terminate()

    def _terminate_process(
        self, t0: float, timeout: float, prefer_wm_close: bool, known_titles: set[str]
    ) -> tuple[int, bool]:
        if self._proc is None:
            return 0, False
        if self._proc.poll() is not None:
            return self._proc.returncode, False
        if prefer_wm_close:
            with suppress(Exception):
                if self._try_wm_close(known_titles):
                    return self._proc.wait(timeout=min(timeout, 8.0)), False
        if self._proc.poll() is not None:
            return self._proc.returncode, False

        self._signal_proc(signal.SIGTERM)
        try:
            return self._proc.wait(timeout=max(1.0, timeout - (time.perf_counter() - t0))), False
        except subprocess.TimeoutExpired:
            self._signal_proc(signal.SIGKILL)
            return self._proc.wait(timeout=5.0), True

    def stop(self, timeout: float = 10.0, prefer_wm_close: bool = True) -> ShutdownMetrics:
        """Gracefully close HackPDM, verify discovery cleanup, and return ShutdownMetrics."""
        t0 = time.perf_counter()
        known_titles = self._close_bridge_and_collect_titles(prefer_wm_close)
        exit_code, timed_out = self._terminate_process(t0, timeout, prefer_wm_close, known_titles)
        elapsed_ms = (time.perf_counter() - t0) * 1000.0

        if self._log_file is not None:
            with suppress(Exception):
                self._log_file.close()
            self._log_file = None

        auto_dir = self.data_dir / "automation"
        discovery_cleaned = not (auto_dir.is_dir() and list(auto_dir.glob("bridge-*.json")))
        if self._discovery_info and self._discovery_info.get("unixSocketPath"):
            sock_path = Path(self._discovery_info["unixSocketPath"])
            if sock_path.exists():
                with suppress(OSError):
                    sock_path.unlink()

        return ShutdownMetrics(
            exit_code=exit_code,
            elapsed_ms=elapsed_ms,
            clean_exit=(not timed_out) and (exit_code in (0, -signal.SIGTERM)),
            discovery_cleaned=discovery_cleaned,
            timed_out=timed_out,
            stderr_tail=self._read_log_tail(30),
        )
