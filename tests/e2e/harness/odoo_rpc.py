"""Stateless Odoo 16.0 JSON-RPC 2.0 client for opaque-box E2E tests."""

from __future__ import annotations

from dataclasses import dataclass
import itertools
import json
from typing import Any
import urllib.error
import urllib.request


class OdooRpcFault(Exception):
    """Raised when Odoo /jsonrpc returns a JSON-RPC 2.0 error payload."""

    def __init__(
        self,
        code: int | None,
        message: str,
        data: Any = None,
        raw_error: dict[str, Any] | None = None,
    ) -> None:
        self.code = code
        self.message = message
        self.data = data
        self.raw_error = raw_error or {}
        if isinstance(data, dict):
            self.exception_name: str | None = data.get("name")
            self.exception_message: str | None = data.get("message")
            self.debug: str | None = data.get("debug")
        else:
            self.exception_name = None
            self.exception_message = str(data) if data is not None else None
            self.debug = None

        detail = self.exception_message or self.message
        prefix = f"[{self.exception_name}] " if self.exception_name else ""
        super().__init__(f"{prefix}{detail} (code={self.code})")


@dataclass
class AuthenticatedSession:
    """Bound Odoo JSON-RPC credentials for an authenticated user."""

    client: "OdooJsonRpcClient"
    db: str
    uid: int
    login: str
    password: str

    def execute_kw(
        self,
        model: str,
        method: str,
        args: list[Any] | None = None,
        kwargs: dict[str, Any] | None = None,
    ) -> Any:
        return self.client.execute_kw(
            self.uid,
            self.password,
            model,
            method,
            args=args if args is not None else [],
            kwargs=kwargs,
            db_override=self.db,
        )

    def execute(self, model: str, method: str, *args: Any) -> Any:
        return self.client.execute(
            self.uid,
            self.password,
            model,
            method,
            *args,
            db_override=self.db,
        )

    def call(self, model: str, method: str, *args: Any, **kwargs: Any) -> Any:
        return self.execute_kw(model, method, args=list(args), kwargs=kwargs or None)


class OdooJsonRpcClient:
    """Direct HTTP POST /jsonrpc client matching HackPDM.Core.Odoo.OdooRpc."""

    def __init__(self, base_url: str, db: str, timeout: float = 30.0) -> None:
        self.base_url = base_url.rstrip("/")
        self.endpoint = f"{self.base_url}/jsonrpc"
        self.db = db
        self.timeout = timeout
        self._id_counter = itertools.count(1)

    def raw_jsonrpc(
        self,
        service: str | None = None,
        method: str | None = None,
        args: list[Any] | None = None,
        req_id: int | str | None = None,
        raw_payload: dict[str, Any] | bytes | str | None = None,
        timeout: float | None = None,
        headers: dict[str, str] | None = None,
    ) -> Any:
        """Send a JSON-RPC 2.0 request (or arbitrary raw payload) to /jsonrpc."""
        if raw_payload is None:
            payload_obj = {
                "jsonrpc": "2.0",
                "method": "call",
                "params": {
                    "service": service,
                    "method": method,
                    "args": args if args is not None else [],
                },
                "id": next(self._id_counter) if req_id is None else req_id,
            }
            body = json.dumps(payload_obj).encode("utf-8")
        elif isinstance(raw_payload, bytes):
            body = raw_payload
        elif isinstance(raw_payload, str):
            body = raw_payload.encode("utf-8")
        else:
            body = json.dumps(raw_payload).encode("utf-8")

        req_headers = {"Content-Type": "application/json"}
        if headers:
            req_headers.update(headers)

        req = urllib.request.Request(self.endpoint, data=body, headers=req_headers, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=timeout or self.timeout) as resp:
                raw_text = resp.read().decode("utf-8")
        except urllib.error.HTTPError as exc:
            err_body = exc.read().decode("utf-8", errors="replace")
            try:
                parsed = json.loads(err_body)
            except ValueError:
                parsed = None
            if isinstance(parsed, dict) and "error" in parsed:
                err = parsed["error"]
                raise OdooRpcFault(
                    err.get("code"),
                    err.get("message", f"HTTP {exc.code}"),
                    err.get("data"),
                    err,
                ) from exc
            raise OdooRpcFault(exc.code, f"HTTP {exc.code}: {err_body}") from exc

        parsed = json.loads(raw_text)
        if isinstance(parsed, dict) and parsed.get("error") is not None:
            err = parsed["error"]
            if isinstance(err, dict):
                raise OdooRpcFault(
                    err.get("code"),
                    err.get("message", "Odoo Server Error"),
                    err.get("data"),
                    err,
                )
            raise OdooRpcFault(None, str(err), None, {"error": err})
        return parsed.get("result") if isinstance(parsed, dict) else parsed

    def version(self) -> dict[str, Any]:
        return self.raw_jsonrpc("common", "version", [])

    def login(self, user: str, password: str, db_override: str | None = None) -> int | bool:
        target_db = db_override or self.db
        return self.raw_jsonrpc("common", "login", [target_db, user, password])

    def authenticate(
        self,
        user: str,
        password: str,
        db_override: str | None = None,
    ) -> AuthenticatedSession:
        target_db = db_override or self.db
        uid = self.login(user, password, db_override=target_db)
        if not isinstance(uid, int) or isinstance(uid, bool) or uid <= 0:
            raise PermissionError(
                f"Odoo authentication failed for user {user!r} on db {target_db!r} (got uid={uid!r})."
            )
        return AuthenticatedSession(
            client=self,
            db=target_db,
            uid=uid,
            login=user,
            password=password,
        )

    def execute_kw(
        self,
        uid: int,
        password: str,
        model: str,
        method: str,
        args: list[Any] | None = None,
        kwargs: dict[str, Any] | None = None,
        db_override: str | None = None,
    ) -> Any:
        target_db = db_override or self.db
        return self.raw_jsonrpc(
            "object",
            "execute_kw",
            [
                target_db,
                uid,
                password,
                model,
                method,
                args if args is not None else [],
                kwargs or {},
            ],
        )

    def execute(
        self,
        uid: int,
        password: str,
        model: str,
        method: str,
        *args: Any,
        db_override: str | None = None,
    ) -> Any:
        target_db = db_override or self.db
        return self.raw_jsonrpc(
            "object",
            "execute",
            [target_db, uid, password, model, method, *args],
        )
