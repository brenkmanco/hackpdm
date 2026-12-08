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
DEFAULT_ODOO_PORT = 28069
DEFAULT_ODOO_URL = f"http://127.0.0.1:{DEFAULT_ODOO_PORT}"

_ENV_STR_DEFAULTS = (
    ("db_name", "HACKPDM_E2E_DB", "e2e_hackpdm"),
    ("admin_login", "HACKPDM_E2E_ADMIN_LOGIN", "admin"),
    ("admin_password", "HACKPDM_E2E_ADMIN_PASSWORD", "admin"),
    ("container_prefix", "HACKPDM_E2E_CONTAINER_PREFIX", "e2e_hackpdm"),
    ("odoo_image", "HACKPDM_E2E_ODOO_IMAGE", "hackpdm-odoo:16.0"),
    ("pg_image", "HACKPDM_E2E_PG_IMAGE", "postgres:15"),
)
_ENV_BOOL_FIELDS = (
    ("headless_ok", "HACKPDM_E2E_HEADLESS_OK"),
    ("skip_client_build", "HACKPDM_E2E_SKIP_CLIENT_BUILD"),
    ("keep_stack", "HACKPDM_E2E_KEEP_STACK"),
    ("baseline_mode", "HACKPDM_E2E_BASELINE_MODE"),
    ("build_odoo_image", "HACKPDM_E2E_BUILD_ODOO_IMAGE"),
    ("prefer_xvfb", "HACKPDM_E2E_PREFER_XVFB"),
)
_ARG_BOOL_FLAGS = ("skip_client_build", "keep_stack", "baseline_mode", "headless_ok")


def detect_repo_root() -> Path:
    """Resolve the repository root from tests/e2e/harness/config.py."""
    return Path(__file__).resolve().parents[3]


def _parse_bool(value: str | bool | None, default: bool = False) -> bool:
    if value is None:
        return default
    if isinstance(value, bool):
        return value
    return value.strip().lower() in {"1", "true", "yes", "on"}


def _optional_path(raw: str | Path | None) -> Path | None:
    return Path(raw) if raw else None


@dataclass
class E2EConfig:
    """Runtime configuration for ephemeral Docker Odoo + Desktop client E2E runs."""

    repo_root: Path = field(default_factory=detect_repo_root)
    odoo_url: str = DEFAULT_ODOO_URL
    odoo_port: int = DEFAULT_ODOO_PORT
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
        if not self.external_odoo and self.odoo_url == DEFAULT_ODOO_URL and self.odoo_port != DEFAULT_ODOO_PORT:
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
            self.repo_root / "Src" / "HackPDM" / "bin" / "x64" / "Debug" / "net10.0-desktop" / "HackPDM.dll"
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
                raise ValueError(f"Unsafe container_prefix {prefix!r}: forbidden substring {bad!r}.")

        if self.external_odoo:
            return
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
        odoo_port = int(environ.get("HACKPDM_E2E_ODOO_PORT", str(DEFAULT_ODOO_PORT)))
        env_odoo_url = environ.get("HACKPDM_E2E_ODOO_URL")

        cfg: dict[str, Any] = {
            "repo_root": Path(environ.get("HACKPDM_E2E_REPO_ROOT") or detect_repo_root()).resolve(),
            "odoo_port": odoo_port,
            "external_odoo": bool(env_odoo_url),
            "odoo_url": env_odoo_url or f"http://127.0.0.1:{odoo_port}",
            "artifacts_dir": _optional_path(environ.get("HACKPDM_E2E_ARTIFACTS_DIR")),
            "client_bin": _optional_path(environ.get("HACKPDM_E2E_CLIENT_BIN")),
            "display": environ.get("DISPLAY"),
        }
        for attr, env_key, default in _ENV_STR_DEFAULTS:
            cfg[attr] = environ.get(env_key, default)
        for attr, env_key in _ENV_BOOL_FIELDS:
            cfg[attr] = _parse_bool(environ.get(env_key), False)

        if args is not None:
            arg_url = getattr(args, "odoo_url", None)
            if arg_url:
                cfg["odoo_url"] = arg_url
                cfg["external_odoo"] = True
                parsed = urlparse(arg_url)
                if parsed.port is not None:
                    cfg["odoo_port"] = parsed.port
            if getattr(args, "odoo_port", None) is not None:
                cfg["odoo_port"] = int(args.odoo_port)
                if not arg_url and not env_odoo_url:
                    cfg["odoo_url"] = f"http://127.0.0.1:{cfg['odoo_port']}"
            if getattr(args, "db", None):
                cfg["db_name"] = args.db
            for attr in ("artifacts_dir", "client_bin"):
                if getattr(args, attr, None):
                    cfg[attr] = Path(getattr(args, attr))
            for attr in _ARG_BOOL_FLAGS:
                if getattr(args, attr, False):
                    cfg[attr] = True

        cfg["odoo_url"] = cfg["odoo_url"].rstrip("/")
        return cls(**cfg)
