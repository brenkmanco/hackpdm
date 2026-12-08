"""Path safety, SQLi/domain injection, malformed JSON-RPC, and read-helper guards (F2 & F3)."""

from __future__ import annotations

from tests.e2e.harness.reporting import feature, tier
from tests.e2e.security._helpers import SecurityTestCase

_INVALID_PATH_NAMES = (
    "..", ".", "../../etc/passwd", "..\\..\\evil.dll", "a/b.txt", "a:b.txt",
    "CON", "nul.txt", "LPT1.sldprt", "trailing.", "trailing ", "a\x00b.txt", ("a" * 256) + ".txt",
)


class TestRpcInjectionAndInput(SecurityTestCase):
    """Input validation, traversal, SQLi, malformed RPC, and dotted-field read security tests."""

    # ------------------------------------------------------------------ Tier 1 (F2)

    @tier(1)
    @feature("F2")
    def test_t1_path_safe_names_accept_valid_unicode_and_reject_traversal(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="pathsafe")
        txt_type = self.vault.sample_types["txt"]
        for prefix in ("plate (rev 2)", "COM10", "ünïcode_part"):
            self.assertGreater(self.make_entry(self.engineer, scratch_dir, prefix=prefix, with_version=False), 0)
        self.assertGreater(self.scratch_dir(self.engineer, parent_id=scratch_dir, prefix="ünïcode_dir"), 0)

        for bad_name in _INVALID_PATH_NAMES:
            exc = (
                ("ValidationError", "UserError", "ValueError")
                if "\x00" in bad_name
                else ("ValidationError", "UserError")
            )
            self.assert_calls_denied(self.engineer, (
                ("hp.entry", "create", [{"name": bad_name, "dir_id": scratch_dir, "type_id": txt_type}]),
                ("hp.directory", "create", [{"name": bad_name, "parent_id": scratch_dir}]),
            ), expected=exc)

    @tier(1)
    @feature("F2")
    def test_t1_case_insensitive_uniqueness_and_like_wildcard_escaping(self) -> None:
        scratch_dir = self.scratch_dir(self.engineer, prefix="ci_like")
        txt_type = self.vault.sample_types["txt"]
        self.make_entry(self.engineer, scratch_dir, name="CaseXTest.txt", content=b"x\n")

        self.assert_rpc_denied(
            self.engineer, "hp.entry", "create",
            [{"name": "casextest.TXT", "dir_id": scratch_dir, "type_id": txt_type}],
            expected=("ValidationError", "UniqueViolation", "IntegrityError"),
            msg_substr="hp_entry_dir_name_ci_uniq",
        )
        _, _, res_dup = self.stage_and_commit_managed(
            self.engineer, [("hp.entry", {"name": "CASEXTEST.txt", "dir_id": scratch_dir, "type_id": txt_type})]
        )
        self.assert_commit_result(res_dup, committed=False)

        # '_' and '%' must be escaped as literal characters (must NOT collide with CaseXTest.txt)
        for literal_name in ("Case_Test.txt", "Case%Test.txt"):
            _, _, res_ok = self.stage_and_commit_managed(
                self.engineer, [("hp.entry", {"name": literal_name, "dir_id": scratch_dir, "type_id": txt_type})]
            )
            self.assert_commit_result(res_ok)
            self.find_managed_entry(scratch_dir, literal_name)

    # ------------------------------------------------------------------ Tier 2 (F2)

    @tier(2)
    @feature("F2")
    def test_t2_read_helpers_reject_password_traversal_and_bad_args(self) -> None:
        clean_eid = self.vault.sample_entries["clean"]
        for sess in (self.viewer, self.engineer, self.pdm_admin):
            self.assert_no_password_leak(
                sess, clean_eid, ("create_uid.password", "write_uid.groups_id.users.password")
            )
        self.assert_calls_denied(self.viewer, (
            ("hp.entry", "smart_read", [None, [clean_eid], ["dir_id.no_such_field"]]),
            ("hp.entry", "smart_read", [None, [clean_eid], ["name.id"]]),
            ("hp.entry", "smart_read", ["bad_domain", [clean_eid], ["name"]]),
            ("hp.entry", "smart_read", [None, [True], ["name"]]),
            ("hp.entry", "smart_read", [None, [clean_eid], "name"]),
            ("hp.entry", "fast_read", [[True], ["name"]]),
            ("hp.entry", "fast_read", [[clean_eid], "name"]),
            ("hp.entry", "related_browse", [[clean_eid], "name", ["id"]]),
            ("hp.entry", "related_browse", [[clean_eid], "no_such", ["id"]]),
        ), expected="UserError")

    @tier(2)
    @feature("F2")
    def test_t2_domain_injection_and_sqli_payloads_safely_rejected_or_parameterized(self) -> None:
        clean_eid = self.vault.sample_entries["clean"]
        for sess in (self.viewer, self.engineer):
            self.assertEqual(sess.search("hp.entry", [("name", "=", "' OR '1'='1")]), [])
            self.assertEqual(
                sess.execute_kw(
                    "hp.entry", "smart_read", [[("name", "ilike", "x'; DROP TABLE hp_entry; --")], None, ["name"]]
                ),
                [],
            )
        self.assertEqual(self.viewer.search("hp.entry", [("id", "=", clean_eid)]), [clean_eid])
        self.assert_args_denied(
            self.engineer, "hp.entry", "search",
            ([[("create_uid.password", "!=", "")]], [[("1=1; SELECT 1", "=", 1)]]),
            expected=("AccessError", "UserError", "ValueError"),
        )
        self.assert_rpc_denied(
            self.engineer, "hp.entry", "smart_read", ["not a list", None, ["name"]], expected="UserError"
        )

    @tier(2)
    @feature("F2")
    def test_t2_malformed_jsonrpc_and_oversized_payload_handling(self) -> None:
        for bad_raw in (
            lambda: self.client.raw_jsonrpc(raw_payload=b"{bad json"),
            lambda: self.client.raw_jsonrpc(raw_payload={"jsonrpc": "2.0", "method": "call", "id": 1}),
            lambda: self.client.raw_jsonrpc("nonexistent_svc", "ping", []),
            lambda: self.client.raw_jsonrpc("common", "nonexistent_method", []),
            lambda: self.engineer.execute_kw("hp.directory", "get_entries", []),
        ):
            self.assert_fault(bad_raw)

        self.assert_calls_denied(self.engineer, (
            ("hp.directory", "get_entries", ["bad"]),
            ("hp.directory", "get_children_directories_by_id", ["bad", False]),
            ("hp.directory", "get_all_entry_ids", ["bad"]),
            ("hp.pdm.commit", "clear_commit", [[]]),
            ("hp.pdm.commit", "start_commit", ["bad"]),
            ("hp.pdm.commit", "start_commit", [[True]]),
        ), expected="UserError")
        self.assert_args_denied(self.pdm_admin, "hp.entry", "permanent_delete", (["bad"], [[True]]))
        self.assertIn("server_version", self.client.version())

    # ------------------------------------------------------------------ Tier 2 (F3)

    @tier(2)
    @feature("F3")
    def test_t2_read_contents_and_dependency_graph_bad_argument_guards(self) -> None:
        vid = self.vault.sample_versions["clean"]
        eid = self.vault.sample_entries["clean"]
        self.assert_args_denied(self.viewer, "hp.version", "read_contents", (
            ["1", 0, 10], [True, 0, 10], [vid, -1, 10], [vid, 0, -5], [999999999, 0, 10],
        ))
        self.assert_args_denied(self.viewer, "hp.entry", "dependency_graph", (
            ["1", "children"], [[True], "children"], [eid, "sideways"], [eid, "children", -1], [eid, "children", 5, 0],
        ))
        self.assert_rpc_denied(
            self.viewer, "hp.version", "get_recursive_dependency_entries",
            [[vid], self.vault.sample_node_id, True], expected="UserError",
        )

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F3")
    def test_t3_pairwise_smart_read_and_related_browse_enforce_record_rules(self) -> None:
        commit_id = self.create_commit(self.engineer, prefix="t3_sr_c")
        staged_id = self.stage_row(
            self.engineer, commit_id, "hp.entry", {"name": "top_secret_uncommitted.txt"}, cleanup=True
        )
        upload_id = self.begin_upload_managed(self.engineer, 4, "a94a8fe5ccb19ba61c4c0873d391e987982fbbd3")

        for other in (self.engineer2, self.viewer):
            self.assertEqual(
                other.execute_kw(
                    "hp.pdm.commit", "smart_read", [[("id", "=", commit_id)], None, ["name", "staged_ids.payload"]]
                ),
                [],
            )
            self.assertEqual(
                other.execute_kw("hp.record.staged", "smart_read", [[("id", "=", staged_id)], None, ["payload"]]), []
            )
            self.assert_calls_denied(other, (
                ("hp.pdm.commit", "smart_read", [None, [commit_id], ["name"]]),
                ("hp.pdm.commit", "fast_read", [[commit_id], ["name"]]),
                ("hp.pdm.commit", "related_browse", [[commit_id], "staged_ids", ["payload"]]),
                ("hp.record.staged", "related_browse", [[staged_id], "committing_id", ["name"]]),
            ))

        self.assert_rpc_denied(self.engineer2, "hp.upload", "read", [[upload_id], ["token"]])
        self.assertEqual(self.engineer2.search_read("hp.upload", [("id", "=", upload_id)], fields=["token"]), [])
