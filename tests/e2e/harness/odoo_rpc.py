"""Stateless Odoo 16.0 JSON-RPC 2.0 client for opaque-box E2E tests."""

from __future__ import annotations

import base64
from dataclasses import dataclass
import itertools
import json
from typing import Any, Sequence
import urllib.error
import urllib.request


def b64_encode(data: bytes) -> str:
    """Encode raw bytes as ASCII base64 for Odoo Binary RPC fields."""
    return base64.b64encode(data).decode("ascii")


def _normalize_ids(ids: int | Sequence[int]) -> list[int]:
    return [int(ids)] if isinstance(ids, int) else [int(i) for i in ids]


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

    @classmethod
    def from_error_payload(cls, err: Any, fallback_msg: str) -> "OdooRpcFault":
        if isinstance(err, dict):
            return cls(err.get("code"), err.get("message", fallback_msg), err.get("data"), err)
        return cls(None, str(err), None, {"error": err})


@dataclass
class AuthenticatedSession:
    """Bound Odoo JSON-RPC credentials with ergonomic ORM helpers."""

    client: "OdooJsonRpcClient"
    db: str
    uid: int
    login: str
    password: str

    def execute_kw(
        self, model: str, method: str, args: list[Any] | None = None, kwargs: dict[str, Any] | None = None
    ) -> Any:
        return self.client.execute_kw(
            self.uid,
            self.password,
            model,
            method,
            args=[] if args is None else args,
            kwargs=kwargs,
            db_override=self.db,
        )

    def execute(self, model: str, method: str, *args: Any) -> Any:
        return self.client.execute(self.uid, self.password, model, method, *args, db_override=self.db)

    def call(self, model: str, method: str, *args: Any, **kwargs: Any) -> Any:
        return self.execute_kw(model, method, args=list(args), kwargs=kwargs or None)

    def create(
        self, model: str, vals: dict[str, Any] | list[dict[str, Any]], context: dict[str, Any] | None = None
    ) -> Any:
        res = self.execute_kw(model, "create", [vals], {"context": context} if context else None)
        return [int(i) for i in res] if isinstance(vals, list) else int(res)

    def write(
        self, model: str, ids: int | Sequence[int], vals: dict[str, Any], context: dict[str, Any] | None = None
    ) -> Any:
        return self.execute_kw(model, "write", [_normalize_ids(ids), vals], {"context": context} if context else None)

    def read(self, model: str, ids: int | Sequence[int], fields: list[str] | None = None) -> list[dict[str, Any]]:
        args: list[Any] = [_normalize_ids(ids)] if fields is None else [_normalize_ids(ids), fields]
        return self.execute_kw(model, "read", args)

    def read_one(self, model: str, rec_id: int, fields: list[str]) -> dict[str, Any]:
        return self.read(model, [int(rec_id)], fields)[0]

    def read_field(self, model: str, rec_id: int, field: str) -> Any:
        return self.read_one(model, rec_id, [field]).get(field)

    def read_m2o_id(self, model: str, rec_id: int, field: str) -> int | None:
        val = self.read_field(model, rec_id, field)
        if isinstance(val, (list, tuple)) and val:
            return int(val[0])
        return int(val) if isinstance(val, int) and not isinstance(val, bool) else None

    def search(self, model: str, domain: list[Any] | None = None, **kwargs: Any) -> list[int]:
        return self.execute_kw(model, "search", [list(domain or [])], kwargs or None)

    def search_read(
        self, model: str, domain: list[Any] | None = None, fields: list[str] | None = None, **kwargs: Any
    ) -> list[dict[str, Any]]:
        opts = {**kwargs, **({"fields": fields} if fields is not None else {})}
        return self.execute_kw(model, "search_read", [list(domain or [])], opts or None)

    def unlink(self, model: str, ids: int | Sequence[int]) -> Any:
        return self.execute_kw(model, "unlink", [_normalize_ids(ids)])

    def lookup_xml_id(self, module: str, name: str, required: bool = True) -> int | None:
        rows = self.search_read(
            "ir.model.data", [("module", "=", module), ("name", "=", name)], fields=["res_id"], limit=1
        )
        if not rows:
            if required:
                raise RuntimeError(f"Missing XML ID {module}.{name} in ir.model.data.")
            return None
        return int(rows[0]["res_id"])


class OdooJsonRpcClient:
    """Direct HTTP POST /jsonrpc client matching HackPDM.Core.Odoo.OdooRpc."""

    def __init__(self, base_url: str, db: str, timeout: float = 30.0) -> None:
        self.base_url = base_url.rstrip("/")
        self.endpoint = f"{self.base_url}/jsonrpc"
        self.db = db
        self.timeout = timeout
        self._id_counter = itertools.count(1)

    def _encode_body(
        self, service: str | None, method: str | None, args: list[Any] | None,
        req_id: int | str | None, raw_payload: dict[str, Any] | bytes | str | None,
    ) -> bytes:
        if raw_payload is None:
            payload = {
                "jsonrpc": "2.0",
                "method": "call",
                "params": {"service": service, "method": method, "args": [] if args is None else args},
                "id": next(self._id_counter) if req_id is None else req_id,
            }
            return json.dumps(payload).encode("utf-8")
        if isinstance(raw_payload, bytes):
            return raw_payload
        return (raw_payload if isinstance(raw_payload, str) else json.dumps(raw_payload)).encode("utf-8")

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
        body = self._encode_body(service, method, args, req_id, raw_payload)
        req_headers = {"Content-Type": "application/json", **(headers or {})}
        req = urllib.request.Request(self.endpoint, data=body, headers=req_headers, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=timeout or self.timeout) as resp:
                raw_text = resp.read().decode("utf-8")
        except urllib.error.HTTPError as exc:
            err_body = exc.read().decode("utf-8", errors="replace")
            try:
                parsed_err = json.loads(err_body)
            except ValueError:
                parsed_err = None
            if isinstance(parsed_err, dict) and "error" in parsed_err:
                raise OdooRpcFault.from_error_payload(parsed_err["error"], f"HTTP {exc.code}") from exc
            raise OdooRpcFault(exc.code, f"HTTP {exc.code}: {err_body}") from exc

        parsed = json.loads(raw_text)
        if isinstance(parsed, dict) and parsed.get("error") is not None:
            raise OdooRpcFault.from_error_payload(parsed["error"], "Odoo Server Error")
        return parsed.get("result") if isinstance(parsed, dict) else parsed

    def version(self) -> dict[str, Any]:
        return self.raw_jsonrpc("common", "version", [])

    def login(self, user: str, password: str, db_override: str | None = None) -> int | bool:
        return self.raw_jsonrpc("common", "login", [db_override or self.db, user, password])

    def authenticate(self, user: str, password: str, db_override: str | None = None) -> AuthenticatedSession:
        target_db = db_override or self.db
        uid = self.login(user, password, db_override=target_db)
        if not isinstance(uid, int) or isinstance(uid, bool) or uid <= 0:
            raise PermissionError(
                f"Odoo authentication failed for user {user!r} on db {target_db!r} (got uid={uid!r})."
            )
        return AuthenticatedSession(client=self, db=target_db, uid=uid, login=user, password=password)

    def execute_kw(
        self, uid: int, password: str, model: str, method: str,
        args: list[Any] | None = None, kwargs: dict[str, Any] | None = None, db_override: str | None = None,
    ) -> Any:
        return self.raw_jsonrpc(
            "object",
            "execute_kw",
            [db_override or self.db, uid, password, model, method, [] if args is None else args, kwargs or {}],
        )

    def execute(
        self, uid: int, password: str, model: str, method: str, *args: Any, db_override: str | None = None
    ) -> Any:
        return self.raw_jsonrpc("object", "execute", [db_override or self.db, uid, password, model, method, *args])
