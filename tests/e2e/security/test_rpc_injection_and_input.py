"""Path safety, SQLi/domain injection, malformed JSON-RPC, and read-helper guards (F2 & F3)."""

from __future__ import annotations

import base64
import unittest

from tests.e2e.harness.odoo_rpc import OdooRpcFault
from tests.e2e.harness.reporting import feature, tier
from tests.e2e.security._helpers import (
    assert_rpc_fault,
    get_security_context,
    make_entry_and_version,
    make_scratch_dir,
    safe_permanent_delete,
    safe_unlink,
    stage_and_commit,
    unique_name,
)


class TestRpcInjectionAndInput(unittest.TestCase):
    """Input validation, traversal, SQLi, malformed RPC, and dotted-field read security tests."""

    @classmethod
    def setUpClass(cls) -> None:
        cls.ctx = get_security_context()

    # ------------------------------------------------------------------ Tier 1 (F2)

    @tier(1)
    @feature("F2")
    def test_t1_path_safe_names_accept_valid_unicode_and_reject_traversal(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="pathsafe")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        txt_type = self.ctx.vault.sample_types["txt"]
        created_entries: list[int] = []
        self.addCleanup(safe_permanent_delete, self.ctx.admin, created_entries)

        # Valid filenames (parentheses, COM10 non-reserved, Unicode)
        for prefix in ("plate (rev 2)", "COM10", "ünïcode_part"):
            fname = unique_name(prefix, ".txt")
            eid = int(
                self.ctx.engineer.execute_kw(
                    "hp.entry",
                    "create",
                    [{"name": fname, "dir_id": scratch_dir, "type_id": txt_type}],
                )
            )
            created_entries.append(eid)
            self.assertGreater(eid, 0)

        # Valid directory name with unicode
        good_dir = int(
            self.ctx.engineer.execute_kw(
                "hp.directory",
                "create",
                [{"name": unique_name("ünïcode_dir"), "parent_id": scratch_dir}],
            )
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [good_dir])
        self.assertGreater(good_dir, 0)

        invalid_names = (
            "..",
            ".",
            "../../etc/passwd",
            "..\\..\\evil.dll",
            "a/b.txt",
            "a:b.txt",
            "CON",
            "nul.txt",
            "LPT1.sldprt",
            "trailing.",
            "trailing ",
            "a\x00b.txt",
            ("a" * 256) + ".txt",
        )
        for bad_name in invalid_names:
            expected_exc = (
                ("ValidationError", "UserError", "ValueError")
                if "\x00" in bad_name
                else ("ValidationError", "UserError")
            )
            assert_rpc_fault(
                self,
                lambda n=bad_name: self.ctx.engineer.execute_kw(
                    "hp.entry",
                    "create",
                    [{"name": n, "dir_id": scratch_dir, "type_id": txt_type}],
                ),
                expected_names=expected_exc,
            )
            assert_rpc_fault(
                self,
                lambda n=bad_name: self.ctx.engineer.execute_kw(
                    "hp.directory",
                    "create",
                    [{"name": n, "parent_id": scratch_dir}],
                ),
                expected_names=expected_exc,
            )

    @tier(1)
    @feature("F2")
    def test_t1_case_insensitive_uniqueness_and_like_wildcard_escaping(self) -> None:
        scratch_dir = make_scratch_dir(self.ctx.engineer, self.ctx.vault.sub_dir_id, prefix="ci_like")
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.directory", [scratch_dir])

        txt_type = self.ctx.vault.sample_types["txt"]
        created_entries: list[int] = []
        self.addCleanup(safe_permanent_delete, self.ctx.admin, created_entries)

        eid_x, _ = make_entry_and_version(
            self.ctx.engineer, scratch_dir, "CaseXTest.txt", txt_type, content=b"x\n"
        )
        created_entries.append(eid_x)

        # Direct create with different casing in same folder -> ValidationError / UniqueViolation
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw(
                "hp.entry",
                "create",
                [{"name": "casextest.TXT", "dir_id": scratch_dir, "type_id": txt_type}],
            ),
            expected_names=("ValidationError", "UniqueViolation", "IntegrityError"),
            msg_substr="hp_entry_dir_name_ci_uniq",
        )

        # Commit with different casing -> errored=True
        c_dup, _, res_dup = stage_and_commit(
            self.ctx.engineer,
            self.ctx.vault.sample_node_id,
            [("hp.entry", {"name": "CASEXTEST.txt", "dir_id": scratch_dir, "type_id": txt_type})],
        )
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_dup])
        self.assertFalse(res_dup["committed"])
        self.assertTrue(res_dup["errored"])

        # '_' and '%' must be escaped as literal characters (must NOT collide with CaseXTest.txt)
        for literal_name in ("Case_Test.txt", "Case%Test.txt"):
            c_ok, _, res_ok = stage_and_commit(
                self.ctx.engineer,
                self.ctx.vault.sample_node_id,
                [("hp.entry", {"name": literal_name, "dir_id": scratch_dir, "type_id": txt_type})],
            )
            self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [c_ok])
            self.assertTrue(res_ok["committed"], f"False collision for {literal_name}: {res_ok}")
            self.assertFalse(res_ok["errored"])
            found = self.ctx.admin.execute_kw(
                "hp.entry", "search", [[("dir_id", "=", scratch_dir), ("name", "=", literal_name)]]
            )
            self.assertEqual(len(found), 1)
            created_entries.extend(found)

    # ------------------------------------------------------------------ Tier 2 (F2)

    @tier(2)
    @feature("F2")
    def test_t2_read_helpers_reject_password_traversal_and_bad_args(self) -> None:
        clean_eid = self.ctx.vault.sample_entries["clean"]

        # Password traversal via dotted field paths must raise AccessError or return only masked/empty values
        def _collect_leaf_values(obj):
            if isinstance(obj, list):
                for item in obj:
                    yield from _collect_leaf_values(item)
            elif isinstance(obj, dict) and "value" in obj:
                yield obj["value"]

        for sess in (self.ctx.viewer, self.ctx.engineer, self.ctx.pdm_admin):
            for secret_path in ("create_uid.password", "write_uid.groups_id.users.password"):
                try:
                    rows = sess.execute_kw(
                        "hp.entry", "smart_read", [None, [clean_eid], [secret_path]]
                    )
                except OdooRpcFault as exc:
                    self.assertIn(
                        "AccessError",
                        exc.exception_name or "",
                        f"Unexpected fault on {secret_path!r}: {exc}",
                    )
                    continue
                for row in rows:
                    vals = list(_collect_leaf_values(row.get(secret_path)))
                    for val in vals:
                        self.assertIn(
                            val,
                            ("", False, None, "********"),
                            f"Password leaked on {secret_path!r} by {sess.login}: {val!r}",
                        )

        # Unknown / non-relational paths & invalid argument types in smart_read
        for bad_call in (
            lambda: self.ctx.viewer.execute_kw("hp.entry", "smart_read", [None, [clean_eid], ["dir_id.no_such_field"]]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "smart_read", [None, [clean_eid], ["name.id"]]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "smart_read", ["bad_domain", [clean_eid], ["name"]]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "smart_read", [None, [True], ["name"]]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "smart_read", [None, [clean_eid], "name"]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "fast_read", [[True], ["name"]]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "fast_read", [[clean_eid], "name"]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "related_browse", [[clean_eid], "name", ["id"]]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "related_browse", [[clean_eid], "no_such", ["id"]]),
        ):
            assert_rpc_fault(self, bad_call, expected_names="UserError")

    @tier(2)
    @feature("F2")
    def test_t2_domain_injection_and_sqli_payloads_safely_rejected_or_parameterized(self) -> None:
        clean_eid = self.ctx.vault.sample_entries["clean"]

        # SQLi strings in domain values are parameterized literally and return []
        for sess in (self.ctx.viewer, self.ctx.engineer):
            self.assertEqual(
                sess.execute_kw("hp.entry", "search", [[("name", "=", "' OR '1'='1")]]), []
            )
            self.assertEqual(
                sess.execute_kw(
                    "hp.entry",
                    "smart_read",
                    [[("name", "ilike", "x'; DROP TABLE hp_entry; --")], None, ["name"]],
                ),
                [],
            )

        # Table hp_entry remains intact
        self.assertEqual(
            self.ctx.viewer.execute_kw("hp.entry", "search", [[("id", "=", clean_eid)]]),
            [clean_eid],
        )

        # Domain search on password / raw SQL expression / malformed string domain rejected
        for bad_domain in (
            [("create_uid.password", "!=", "")],
            [("1=1; SELECT 1", "=", 1)],
        ):
            assert_rpc_fault(
                self,
                lambda d=bad_domain: self.ctx.engineer.execute_kw("hp.entry", "search", [d]),
                expected_names=("AccessError", "UserError", "ValueError"),
            )

        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer.execute_kw("hp.entry", "smart_read", ["not a list", None, ["name"]]),
            expected_names="UserError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_malformed_jsonrpc_and_oversized_payload_handling(self) -> None:
        # Malformed JSON body -> JSON-RPC error / OdooRpcFault (not an unhandled crash)
        assert_rpc_fault(self, lambda: self.ctx.client.raw_jsonrpc(raw_payload=b"{bad json"))

        # Missing params, unknown service, unknown method, wrong arity
        assert_rpc_fault(
            self,
            lambda: self.ctx.client.raw_jsonrpc(
                raw_payload={"jsonrpc": "2.0", "method": "call", "id": 1}
            ),
        )
        assert_rpc_fault(
            self, lambda: self.ctx.client.raw_jsonrpc("nonexistent_svc", "ping", [])
        )
        assert_rpc_fault(
            self, lambda: self.ctx.client.raw_jsonrpc("common", "nonexistent_method", [])
        )
        assert_rpc_fault(
            self, lambda: self.ctx.engineer.execute_kw("hp.directory", "get_entries", [])
        )

        # Invalid arguments to server RPCs must raise UserError (not silent []/{})
        for bad_rpc in (
            lambda: self.ctx.engineer.execute_kw("hp.directory", "get_entries", ["bad"]),
            lambda: self.ctx.engineer.execute_kw("hp.directory", "get_children_directories_by_id", ["bad", False]),
            lambda: self.ctx.engineer.execute_kw("hp.directory", "get_all_entry_ids", ["bad"]),
            lambda: self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", ["bad"]),
            lambda: self.ctx.pdm_admin.execute_kw("hp.entry", "permanent_delete", [[True]]),
            lambda: self.ctx.engineer.execute_kw("hp.pdm.commit", "clear_commit", [[]]),
            lambda: self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", ["bad"]),
            lambda: self.ctx.engineer.execute_kw("hp.pdm.commit", "start_commit", [[True]]),
        ):
            assert_rpc_fault(self, bad_rpc, expected_names="UserError")

        # Server remains healthy afterward
        self.assertIn("server_version", self.ctx.client.version())

    # ------------------------------------------------------------------ Tier 2 (F3)

    @tier(2)
    @feature("F3")
    def test_t2_read_contents_and_dependency_graph_bad_argument_guards(self) -> None:
        vid = self.ctx.vault.sample_versions["clean"]
        eid = self.ctx.vault.sample_entries["clean"]

        for bad_read in (
            lambda: self.ctx.viewer.execute_kw("hp.version", "read_contents", ["1", 0, 10]),
            lambda: self.ctx.viewer.execute_kw("hp.version", "read_contents", [True, 0, 10]),
            lambda: self.ctx.viewer.execute_kw("hp.version", "read_contents", [vid, -1, 10]),
            lambda: self.ctx.viewer.execute_kw("hp.version", "read_contents", [vid, 0, -5]),
            lambda: self.ctx.viewer.execute_kw("hp.version", "read_contents", [999999999, 0, 10]),
        ):
            assert_rpc_fault(self, bad_read, expected_names="UserError")

        for bad_graph in (
            lambda: self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", ["1", "children"]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [[True], "children"]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [eid, "sideways"]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [eid, "children", -1]),
            lambda: self.ctx.viewer.execute_kw("hp.entry", "dependency_graph", [eid, "children", 5, 0]),
            lambda: self.ctx.viewer.execute_kw(
                "hp.version",
                "get_recursive_dependency_entries",
                [[vid], self.ctx.vault.sample_node_id, True],
            ),
        ):
            assert_rpc_fault(self, bad_graph, expected_names="UserError")

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F3")
    def test_t3_pairwise_smart_read_and_related_browse_enforce_record_rules(self) -> None:
        commit_id = int(
            self.ctx.engineer.execute_kw(
                "hp.pdm.commit",
                "create",
                [{"name": unique_name("t3_sr_c"), "node_by": self.ctx.vault.sample_node_id}],
            )
        )
        staged_id = int(
            self.ctx.engineer.execute_kw(
                "hp.record.staged",
                "create",
                [
                    {
                        "committing_id": commit_id,
                        "commit_id": commit_id,
                        "target_model": "hp.entry",
                        "payload": {"name": "top_secret_uncommitted.txt"},
                    }
                ],
            )
        )
        up = self.ctx.engineer.execute_kw(
            "hp.upload", "upload_begin", [4, "a94a8fe5ccb19ba61c4c0873d391e987982fbbd3"]
        )
        upload_id = int(up["id"])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.record.staged", [staged_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.pdm.commit", [commit_id])
        self.addCleanup(safe_unlink, self.ctx.admin, "hp.upload", [upload_id])

        # engineer2 & viewer must never read engineer's commit/staged/upload via smart_read/fast_read/related_browse
        for other in (self.ctx.engineer2, self.ctx.viewer):
            # smart_read with ids only -> check_access_rule raises AccessError
            assert_rpc_fault(
                self,
                lambda o=other: o.execute_kw("hp.pdm.commit", "smart_read", [None, [commit_id], ["name"]]),
                expected_names="AccessError",
            )
            # smart_read with domain -> record rule filters out -> []
            self.assertEqual(
                other.execute_kw(
                    "hp.pdm.commit", "smart_read", [[("id", "=", commit_id)], None, ["name", "staged_ids.payload"]]
                ),
                [],
            )
            self.assertEqual(
                other.execute_kw(
                    "hp.record.staged", "smart_read", [[("id", "=", staged_id)], None, ["payload"]]
                ),
                [],
            )
            # fast_read -> AccessError
            assert_rpc_fault(
                self,
                lambda o=other: o.execute_kw("hp.pdm.commit", "fast_read", [[commit_id], ["name"]]),
                expected_names="AccessError",
            )
            # related_browse -> AccessError
            assert_rpc_fault(
                self,
                lambda o=other: o.execute_kw(
                    "hp.pdm.commit", "related_browse", [[commit_id], "staged_ids", ["payload"]]
                ),
                expected_names="AccessError",
            )
            assert_rpc_fault(
                self,
                lambda o=other: o.execute_kw(
                    "hp.record.staged", "related_browse", [[staged_id], "committing_id", ["name"]]
                ),
                expected_names="AccessError",
            )

        # engineer2 also blocked from hp.upload read/search_read
        assert_rpc_fault(
            self,
            lambda: self.ctx.engineer2.execute_kw("hp.upload", "read", [[upload_id], ["token"]]),
            expected_names="AccessError",
        )
        self.assertEqual(
            self.ctx.engineer2.execute_kw("hp.upload", "search_read", [[("id", "=", upload_id)]], {"fields": ["token"]}),
            [],
        )
