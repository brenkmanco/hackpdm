"""E2E tests for Feature F4: Automation Bridge protocol, commands, policies, and cancellation."""

from __future__ import annotations

import json
from pathlib import Path
import stat
import time

from tests.e2e.client._helpers import (
    ClientE2ETestCase,
    SharedClientTestCase,
    assert_clean_shutdown,
    assert_command_error,
    assert_commands_error,
    spawn_client,
)
from tests.e2e.harness.client_driver import AutomationBridgeClient, AutomationProtocolError
from tests.e2e.harness.reporting import feature, tier


class TestAutomationBridgeF4(SharedClientTestCase):
    """Tier 1 & protocol Tier 2 tests for F4 Automation Bridge & Commands."""

    LOGIN_ROLE = "engineer"

    @tier(1)
    @feature("F4")
    def test_discovery_file_permissions_and_schema(self) -> None:
        files = list((self.client_proc.data_dir / "automation").glob("bridge-*.json"))
        self.assertEqual(len(files), 1, f"Expected single discovery file, found {files}")
        disc_path = files[0]
        mode = stat.S_IMODE(disc_path.stat().st_mode)
        self.assertEqual(mode, 0o600, f"Discovery file must be 0600, got {oct(mode)}")

        data = json.loads(disc_path.read_text(encoding="utf-8"))
        self.assertEqual(data.get("protocol"), "hackpdm-automation")
        self.assertEqual(data.get("protocolVersion"), "1.0")
        self.assertEqual(data.get("framing"), "ndjson")
        self.assertIsInstance(data.get("pid"), int)
        self.assertTrue(Path(data["unixSocketPath"]).exists())
        self.assertGreaterEqual(len(data.get("token", "")), 16)
        policy = data.get("policy") or {}
        self.assertFalse(policy.get("readOnly"))
        self.assertTrue(policy.get("allowDestructive"))
        self.assertEqual(policy.get("denied"), [])

    @tier(1)
    @feature("F4")
    def test_handshake_ping_and_automation_describe(self) -> None:
        info = self.bridge.protocol_info or {}
        self.assertEqual(info.get("protocolVersion"), "1.0")
        self.assertEqual(info.get("product"), "HackPDM")
        self.assertGreaterEqual(info.get("commandCount", 0), 50)

        pong = self.bridge.ping()
        self.assertIs(pong.get("pong"), True)
        self.assertTrue(pong.get("time"))

        desc = self.bridge.call("automation.describe")
        self.assertEqual(desc.get("protocolVersion"), "1.0")
        self.assertIs(desc.get("uiAvailable"), True)
        self.assertIs(desc.get("loggedIn"), True)
        self.assertGreaterEqual(desc.get("commandCount", 0), 50)

    @tier(1)
    @feature("F4")
    def test_commands_list_filtering_and_odoo_models(self) -> None:
        pdm_names = {c["name"] for c in self.bridge.list_commands(category="pdm")}
        self.assertTrue(
            {"pdm.get_latest", "pdm.checkout", "pdm.commit", "pdm.undo_checkout", "pdm.delete"}.issubset(pdm_names),
            f"Missing PDM commands in {pdm_names}",
        )
        self.assertTrue(any(c["name"] == "graph.load" for c in self.bridge.list_commands(search="graph")))

        models = self.bridge.call("odoo.models")
        self.assertEqual(len(models), 17, f"Expected 17 documented odoo.models, got {len(models)}")
        by_name = {m["model"]: m["purpose"] for m in models}
        self.assertIn("hp.version", by_name)
        self.assertIn("hp_version_relationship", by_name["hp.version"])
        self.assertNotIn("hp.version.relationship", by_name)

    @tier(1)
    @feature("F4")
    def test_events_subscribe_and_poll_on_navigation(self) -> None:
        sub = self.bridge.subscribe("ui.")
        self.assertIs(sub.get("subscribed"), True)
        start_seq = int(sub.get("lastSequence", 0))
        try:
            self.bridge.call("nav.go", {"page": "Configuration"})
            ev = self.bridge.wait_event(
                lambda e: e.get("kind") == "ui.navigated"
                and (e.get("payload") or {}).get("page") == "ConfigurationView",
                timeout=10.0,
            )
            self.assertEqual(ev["payload"]["page"], "ConfigurationView")

            polled = self.bridge.call("events.poll", {"after": start_seq, "kind_prefix": "ui."})
            self.assertIn("ui.navigated", [e.get("kind") for e in polled.get("events", [])])
        finally:
            self.assertIs(self.bridge.unsubscribe().get("subscribed"), False)

    @tier(1)
    @feature("F4")
    def test_operations_status_and_file_manager_open_folder(self) -> None:
        opened = self.bridge.call(
            "file_manager.open_folder", {"path": "Projects/Assembly", "file_name": "arm.sldasm"}, timeout=30.0
        )
        self.assertIs(opened.get("loaded"), True)
        self.assertGreaterEqual(opened.get("entryCount", 0), 5)
        self.assertIn("arm.sldasm", [e.get("name") for e in opened.get("selectedEntries", [])])

        op_status = self.bridge.call("operations.status", {"lines": 10})
        for key in ("state", "log", "openDialogs"):
            self.assertIn(key, op_status)

    @tier(1)
    @feature("F4")
    def test_cancel_request_cancels_inflight_command(self) -> None:
        t0 = time.monotonic()
        req_id, fut = self.bridge.call_async(
            "events.wait", {"kind_prefix": "never.emitted.e2e.", "timeout_ms": 30000}, timeout=35.0
        )
        time.sleep(0.15)
        self.assertIs(self.bridge.cancel(req_id, timeout=5.0), True)

        res = fut.result(timeout=5.0)
        elapsed = time.monotonic() - t0
        self.assertLess(elapsed, 5.0, f"Cancelled command took too long: {elapsed:.2f}s")
        self.assertIs(res.get("ok"), False)
        self.assertEqual((res.get("error") or {}).get("code"), "cancelled")

    @tier(2)
    @feature("F4")
    def test_wrong_token_and_missing_initialize_rejected(self) -> None:
        sock_path = (self.client_proc._discovery_info or {})["unixSocketPath"]

        with AutomationBridgeClient(sock_path, self.bridge.token) as raw_cli:
            with self.assertRaises(AutomationProtocolError) as ctx_uninit:
                raw_cli.ping(timeout=5.0)
            self.assertEqual(ctx_uninit.exception.code, -32002)

        with AutomationBridgeClient(sock_path, "wrong-token-1234567890") as bad_cli:
            with self.assertRaises(AutomationProtocolError) as ctx_bad_tok:
                bad_cli.initialize(timeout=5.0)
            self.assertEqual(ctx_bad_tok.exception.code, -32001)

    @tier(2)
    @feature("F4")
    def test_malformed_json_and_duplicate_initialize_rejected(self) -> None:
        sock_path = (self.client_proc._discovery_info or {})["unixSocketPath"]
        with AutomationBridgeClient(sock_path, self.bridge.token) as cli:
            cli.initialize()
            dup_init = {
                "jsonrpc": "2.0",
                "id": 99001,
                "method": "initialize",
                "params": {"token": self.bridge.token},
            }
            for payload, expected_code in (("{invalid-json", -32700), ("[1, 2, 3]", -32600), (dup_init, -32600)):
                err_resp = cli.send_raw_request(payload)
                self.assertIsNotNone(err_resp)
                self.assertEqual(err_resp["error"]["code"], expected_code)

            assert_command_error(self, lambda: cli.call("no.such.command"), "unknown_command")


class TestAutomationPoliciesAndShutdownF4(ClientE2ETestCase):
    """Tier 2 policy isolation and non-blocking shutdown tests for F4."""

    @tier(2)
    @feature("F4")
    def test_readonly_policy_blocks_state_changes(self) -> None:
        with spawn_client(self.ctx, read_only=True) as (_, bridge):
            self.assertIs(bridge.ping().get("pong"), True)
            self.assertIs(bridge.call("automation.describe")["policy"]["ReadOnly"], True)
            self.assertIn("vault", bridge.call("config.get"))
            assert_commands_error(
                self,
                bridge,
                (
                    ("settings.set", {"key": "e2e_ro_test", "value": "x"}),
                    ("nav.go", {"page": "Settings"}),
                    ("odoo.write", {"model": "hp.entry", "ids": [1], "values": {"name": "x"}}),
                ),
                "disabled",
            )

    @tier(2)
    @feature("F4")
    def test_no_destructive_policy_blocks_odoo_write_create_unlink_and_pdm_delete(self) -> None:
        with spawn_client(self.ctx, no_destructive=True, auto_login_user=self.ctx.vault.engineer) as (_, bridge):
            self.assertIs(bridge.call("automation.describe")["policy"]["AllowDestructive"], False)
            self.assertIs(bridge.call("session.status").get("loggedIn"), True)
            rows = bridge.call(
                "odoo.search_read", {"model": "hp.directory", "domain": [["id", "=", 1]], "fields": ["id", "name"]}
            )
            self.assertEqual(len(rows), 1)

            clean_eid = self.ctx.vault.sample_entries["clean"]
            clean_vid = self.ctx.vault.sample_versions["clean"]
            assert_commands_error(
                self,
                bridge,
                (
                    ("odoo.create", {"model": "hp.entry", "values": {"name": "x"}}),
                    ("odoo.write", {"model": "hp.entry", "ids": [clean_eid], "values": {"name": "x"}}),
                    ("odoo.unlink", {"model": "hp.entry", "ids": [clean_eid]}),
                    ("odoo.execute", {"model": "hp.entry", "method": "search", "args": [[]]}),
                    ("odoo.call", {"service": "common", "method": "version", "args": []}),
                    ("entries.upload_preview", {"version_id": clean_vid, "base64": "AA=="}),
                    ("pdm.delete", {"entry_ids": [clean_eid]}),
                    ("pdm.permanent_delete", {"entry_ids": [clean_eid]}),
                    ("pdm.download_versions", {"version_ids": [clean_vid]}),
                ),
                "disabled",
            )

    @tier(2)
    @feature("F4")
    def test_deny_pattern_blocks_category_wildcard(self) -> None:
        with spawn_client(self.ctx, deny="odoo.*,settings.set") as (_, bridge):
            self.assertIn("loggedIn", bridge.call("session.status"))
            assert_commands_error(
                self,
                bridge,
                (
                    ("odoo.version", None),
                    ("odoo.search_read", {"model": "hp.directory"}),
                    ("settings.set", {"key": "e2e_deny_key", "value": 1}),
                ),
                "disabled",
            )

    @tier(2)
    @feature("F4")
    def test_non_blocking_shutdown_under_active_subscription(self) -> None:
        with spawn_client(self.ctx) as (proc, bridge):
            bridge.subscribe("")
            bridge.call("nav.go", {"page": "Settings"})
            assert_clean_shutdown(self, proc.stop(timeout=10.0, prefer_wm_close=True))
