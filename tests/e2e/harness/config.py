"""Configuration and safety guards for the HackPDM E2E test harness."""

from __future__ import annotations

from dataclasses import dataclass, field
from datetime import datetime, timezone
import os
from pathlib import Path
from typing import Any, Mapping
from urllib.parse import urlparse


FORBIDDEN_CONTAINER_SUBSTRINGS = ("hackpdm-dev", "hackpdm-smoke", "hub-postgres", "algotrader")
FORBIDDEN_MANAGED_PORTS = frozenset({8069, 5432})


def detect_repo_root() -> Path:
    """Resolve the repository root from tests/e2e/harness/config.py."""
    return Path(__file__).resolve().parents[3]


def _parse_bool(value: str | bool | None, default: bool = False) -> bool:
    if value is None:
        return default
    if isinstance(value, bool):
        return value
    return value.strip().lower() in {"1", "true", "yes", "on"}


@dataclass
class E2EConfig:
    """Runtime configuration for ephemeral Docker Odoo + Desktop client E2E runs."""

    repo_root: Path = field(default_factory=detect_repo_root)
    odoo_url: str = "http://127.0.0.1:28069"
    odoo_port: int = 28069
    db_name: str = "e2e_hackpdm"
    admin_login: str = "admin"
    admin_password: str = "admin"
    container_prefix: str = "e2e_hackpdm"
    artifacts_dir: Path | None = None
    client_bin: Path | None = None
    display: str | None = field(default_factory=lambda: os.environ.get("DISPLAY"))
    headless_ok: bool = False
    skip_client_build: bool = False
    keep_stack: bool = False
    baseline_mode: bool = False
    odoo_image: str = "hackpdm-odoo:16.0"
    pg_image: str = "postgres:15"
    external_odoo: bool = False
    build_odoo_image: bool = False
    prefer_xvfb: bool = False

    def __post_init__(self) -> None:
        self.repo_root = Path(self.repo_root).resolve()
        self.odoo_url = self.odoo_url.rstrip("/")
        if not self.external_odoo and self.odoo_url == "http://127.0.0.1:28069" and self.odoo_port != 28069:
            self.odoo_url = f"http://127.0.0.1:{self.odoo_port}"
        if self.artifacts_dir is None:
            stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
            self.artifacts_dir = self.repo_root / "TestResults" / "e2e" / stamp
        else:
            self.artifacts_dir = Path(self.artifacts_dir).resolve()

        if self.client_bin is not None:
            self.client_bin = Path(self.client_bin).resolve()

        self.validate_safety()

    @property
    def resolved_client_bin(self) -> Path:
        if self.client_bin is not None:
            return self.client_bin
        return (
            self.repo_root
            / "Src"
            / "HackPDM"
            / "bin"
            / "x64"
            / "Debug"
            / "net10.0-desktop"
            / "HackPDM.dll"
        )

    @property
    def client_csproj(self) -> Path:
        return self.repo_root / "Src" / "HackPDM" / "HackPDM.csproj"

    def validate_safety(self) -> None:
        """Enforce strict container naming and port isolation guards."""
        prefix = (self.container_prefix or "").strip()
        if not prefix.startswith("e2e_"):
            raise ValueError(
                f"Unsafe container_prefix {prefix!r}: must start with 'e2e_' to isolate from dev/smoke containers."
            )
        lowered = prefix.lower()
        for bad in FORBIDDEN_CONTAINER_SUBSTRINGS:
            if bad in lowered:
                raise ValueError(
                    f"Unsafe container_prefix {prefix!r}: forbidden substring {bad!r}."
                )

        if not self.external_odoo:
            if self.odoo_port in FORBIDDEN_MANAGED_PORTS:
                raise ValueError(
                    f"Refusing to manage an ephemeral Docker Odoo stack on forbidden host port {self.odoo_port} "
                    f"(dev/Postgres ports {sorted(FORBIDDEN_MANAGED_PORTS)} are reserved)."
                )
            parsed = urlparse(self.odoo_url)
            if parsed.port in FORBIDDEN_MANAGED_PORTS:
                raise ValueError(
                    f"Refusing managed Docker Odoo URL {self.odoo_url!r} using forbidden port {parsed.port}."
                )
            if parsed.hostname not in (None, "127.0.0.1", "localhost"):
                raise ValueError(
                    f"Managed Docker Odoo URL must bind to loopback (127.0.0.1/localhost), got {parsed.hostname!r}."
                )

    @classmethod
    def from_env_and_args(
        cls,
        args: Any | None = None,
        env: Mapping[str, str] | None = None,
    ) -> "E2EConfig":
        """Build an E2EConfig from defaults -> HACKPDM_E2E_* env vars -> CLI args."""
        environ = os.environ if env is None else env
        repo_root = Path(environ.get("HACKPDM_E2E_REPO_ROOT") or detect_repo_root()).resolve()

        odoo_port = int(environ.get("HACKPDM_E2E_ODOO_PORT", "28069"))
        env_odoo_url = environ.get("HACKPDM_E2E_ODOO_URL")
        external_odoo = bool(env_odoo_url)
        odoo_url = env_odoo_url or f"http://127.0.0.1:{odoo_port}"

        db_name = environ.get("HACKPDM_E2E_DB", "e2e_hackpdm")
        admin_login = environ.get("HACKPDM_E2E_ADMIN_LOGIN", "admin")
        admin_password = environ.get("HACKPDM_E2E_ADMIN_PASSWORD", "admin")
        container_prefix = environ.get("HACKPDM_E2E_CONTAINER_PREFIX", "e2e_hackpdm")
        artifacts_env = environ.get("HACKPDM_E2E_ARTIFACTS_DIR")
        artifacts_dir = Path(artifacts_env) if artifacts_env else None
        client_bin_env = environ.get("HACKPDM_E2E_CLIENT_BIN")
        client_bin = Path(client_bin_env) if client_bin_env else None
        display = environ.get("DISPLAY")
        headless_ok = _parse_bool(environ.get("HACKPDM_E2E_HEADLESS_OK"), False)
        skip_client_build = _parse_bool(environ.get("HACKPDM_E2E_SKIP_CLIENT_BUILD"), False)
        keep_stack = _parse_bool(environ.get("HACKPDM_E2E_KEEP_STACK"), False)
        baseline_mode = _parse_bool(environ.get("HACKPDM_E2E_BASELINE_MODE"), False)
        odoo_image = environ.get("HACKPDM_E2E_ODOO_IMAGE", "hackpdm-odoo:16.0")
        pg_image = environ.get("HACKPDM_E2E_PG_IMAGE", "postgres:15")
        build_odoo_image = _parse_bool(environ.get("HACKPDM_E2E_BUILD_ODOO_IMAGE"), False)
        prefer_xvfb = _parse_bool(environ.get("HACKPDM_E2E_PREFER_XVFB"), False)

        if args is not None:
            arg_url = getattr(args, "odoo_url", None)
            if arg_url:
                odoo_url = arg_url
                external_odoo = True
                parsed = urlparse(arg_url)
                if parsed.port is not None:
                    odoo_port = parsed.port
            if getattr(args, "odoo_port", None) is not None:
                odoo_port = int(args.odoo_port)
                if not arg_url and not env_odoo_url:
                    odoo_url = f"http://127.0.0.1:{odoo_port}"
            if getattr(args, "db", None):
                db_name = args.db
            if getattr(args, "artifacts_dir", None):
                artifacts_dir = Path(args.artifacts_dir)
            if getattr(args, "client_bin", None):
                client_bin = Path(args.client_bin)
            if getattr(args, "skip_client_build", False):
                skip_client_build = True
            if getattr(args, "keep_stack", False):
                keep_stack = True
            if getattr(args, "baseline_mode", False):
                baseline_mode = True
            if getattr(args, "headless_ok", False):
                headless_ok = True

        return cls(
            repo_root=repo_root,
            odoo_url=odoo_url.rstrip("/"),
            odoo_port=odoo_port,
            db_name=db_name,
            admin_login=admin_login,
            admin_password=admin_password,
            container_prefix=container_prefix,
            artifacts_dir=artifacts_dir,
            client_bin=client_bin,
            display=display,
            headless_ok=headless_ok,
            skip_client_build=skip_client_build,
            keep_stack=keep_stack,
            baseline_mode=baseline_mode,
            odoo_image=odoo_image,
            pg_image=pg_image,
            external_odoo=external_odoo,
            build_odoo_image=build_odoo_image,
            prefer_xvfb=prefer_xvfb,
        )
