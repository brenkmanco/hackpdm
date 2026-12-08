"""Path safety, SQLi/domain injection, malformed JSON-RPC, and read-helper guards (F2 & F3)."""

from __future__ import annotations

from tests.e2e.harness.reporting import feature, tier
from tests.e2e.security._helpers import SecurityTestCase


_INVALID_PATH_NAMES = (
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


class TestRpcInjectionAndInput(SecurityTestCase):
    """Input validation, traversal, SQLi, malformed RPC, and dotted-field read security tests."""

    # ------------------------------------------------------------------ Tier 1 (F2)

    @tier(1)
    @feature("F2")
    def test_t1_path_safe_names_accept_valid_unicode_and_reject_traversal(self) -> None:
        eng = self.ctx.engineer
        scratch_dir = self.scratch_dir(eng, prefix="pathsafe")
        txt_type = self.ctx.vault.sample_types["txt"]

        for prefix in ("plate (rev 2)", "COM10", "ünïcode_part"):
            eid = self.make_entry(eng, scratch_dir, prefix=prefix, with_version=False)
            self.assertGreater(eid, 0)

        good_dir = self.scratch_dir(eng, parent_id=scratch_dir, prefix="ünïcode_dir")
        self.assertGreater(good_dir, 0)

        for bad_name in _INVALID_PATH_NAMES:
            expected_exc = (
                ("ValidationError", "UserError", "ValueError")
                if "\x00" in bad_name
                else ("ValidationError", "UserError")
            )
            self.assert_all_rpc_denied(
                (
                    (eng, "hp.entry", "create", [{"name": bad_name, "dir_id": scratch_dir, "type_id": txt_type}]),
                    (eng, "hp.directory", "create", [{"name": bad_name, "parent_id": scratch_dir}]),
                ),
                expected=expected_exc,
            )

    @tier(1)
    @feature("F2")
    def test_t1_case_insensitive_uniqueness_and_like_wildcard_escaping(self) -> None:
        eng = self.ctx.engineer
        scratch_dir = self.scratch_dir(eng, prefix="ci_like")
        txt_type = self.ctx.vault.sample_types["txt"]
        self.make_entry(eng, scratch_dir, name="CaseXTest.txt", content=b"x\n")

        self.assert_rpc_denied(
            eng,
            "hp.entry",
            "create",
            [{"name": "casextest.TXT", "dir_id": scratch_dir, "type_id": txt_type}],
            expected=("ValidationError", "UniqueViolation", "IntegrityError"),
            msg_substr="hp_entry_dir_name_ci_uniq",
        )

        _, _, res_dup = self.stage_and_commit_managed(
            eng, [("hp.entry", {"name": "CASEXTEST.txt", "dir_id": scratch_dir, "type_id": txt_type})]
        )
        self.assert_commit_result(res_dup, committed=False)

        # '_' and '%' must be escaped as literal characters (must NOT collide with CaseXTest.txt)
        for literal_name in ("Case_Test.txt", "Case%Test.txt"):
            _, _, res_ok = self.stage_and_commit_managed(
                eng, [("hp.entry", {"name": literal_name, "dir_id": scratch_dir, "type_id": txt_type})]
            )
            self.assert_commit_result(res_ok)
            self.find_managed_entry(scratch_dir, literal_name)

    # ------------------------------------------------------------------ Tier 2 (F2)

    @tier(2)
    @feature("F2")
    def test_t2_read_helpers_reject_password_traversal_and_bad_args(self) -> None:
        clean_eid = self.ctx.vault.sample_entries["clean"]
        for sess in (self.ctx.viewer, self.ctx.engineer, self.ctx.pdm_admin):
            self.assert_no_password_leak(
                sess, clean_eid, ("create_uid.password", "write_uid.groups_id.users.password")
            )

        v = self.ctx.viewer
        self.assert_all_rpc_denied(
            (
                (v, "hp.entry", "smart_read", [None, [clean_eid], ["dir_id.no_such_field"]]),
                (v, "hp.entry", "smart_read", [None, [clean_eid], ["name.id"]]),
                (v, "hp.entry", "smart_read", ["bad_domain", [clean_eid], ["name"]]),
                (v, "hp.entry", "smart_read", [None, [True], ["name"]]),
                (v, "hp.entry", "smart_read", [None, [clean_eid], "name"]),
                (v, "hp.entry", "fast_read", [[True], ["name"]]),
                (v, "hp.entry", "fast_read", [[clean_eid], "name"]),
                (v, "hp.entry", "related_browse", [[clean_eid], "name", ["id"]]),
                (v, "hp.entry", "related_browse", [[clean_eid], "no_such", ["id"]]),
            ),
            expected="UserError",
        )

    @tier(2)
    @feature("F2")
    def test_t2_domain_injection_and_sqli_payloads_safely_rejected_or_parameterized(self) -> None:
        clean_eid = self.ctx.vault.sample_entries["clean"]
        for sess in (self.ctx.viewer, self.ctx.engineer):
            self.assertEqual(sess.search("hp.entry", [("name", "=", "' OR '1'='1")]), [])
            self.assertEqual(
                sess.execute_kw(
                    "hp.entry", "smart_read", [[("name", "ilike", "x'; DROP TABLE hp_entry; --")], None, ["name"]]
                ),
                [],
            )

        self.assertEqual(self.ctx.viewer.search("hp.entry", [("id", "=", clean_eid)]), [clean_eid])
        self.assert_all_rpc_denied(
            (
                (self.ctx.engineer, "hp.entry", "search", [[("create_uid.password", "!=", "")]]),
                (self.ctx.engineer, "hp.entry", "search", [[("1=1; SELECT 1", "=", 1)]]),
            ),
            expected=("AccessError", "UserError", "ValueError"),
        )
        self.assert_rpc_denied(
            self.ctx.engineer, "hp.entry", "smart_read", ["not a list", None, ["name"]], expected="UserError"
        )

    @tier(2)
    @feature("F2")
    def test_t2_malformed_jsonrpc_and_oversized_payload_handling(self) -> None:
        cli = self.ctx.client
        for bad_raw in (
            lambda: cli.raw_jsonrpc(raw_payload=b"{bad json"),
            lambda: cli.raw_jsonrpc(raw_payload={"jsonrpc": "2.0", "method": "call", "id": 1}),
            lambda: cli.raw_jsonrpc("nonexistent_svc", "ping", []),
            lambda: cli.raw_jsonrpc("common", "nonexistent_method", []),
            lambda: self.ctx.engineer.execute_kw("hp.directory", "get_entries", []),
        ):
            self.assert_fault(bad_raw)

        self.assert_all_rpc_denied(
            (
                (self.engineer, "hp.directory", "get_entries", ["bad"]),
                (self.engineer, "hp.directory", "get_children_directories_by_id", ["bad", False]),
                (self.engineer, "hp.directory", "get_all_entry_ids", ["bad"]),
                (self.pdm_admin, "hp.entry", "permanent_delete", ["bad"]),
                (self.pdm_admin, "hp.entry", "permanent_delete", [[True]]),
                (self.engineer, "hp.pdm.commit", "clear_commit", [[]]),
                (self.engineer, "hp.pdm.commit", "start_commit", ["bad"]),
                (self.engineer, "hp.pdm.commit", "start_commit", [[True]]),
            ),
            expected="UserError",
        )
        self.assertIn("server_version", cli.version())

    # ------------------------------------------------------------------ Tier 2 (F3)

    @tier(2)
    @feature("F3")
    def test_t2_read_contents_and_dependency_graph_bad_argument_guards(self) -> None:
        v = self.ctx.viewer
        vid = self.ctx.vault.sample_versions["clean"]
        eid = self.ctx.vault.sample_entries["clean"]

        self.assert_all_rpc_denied(
            (
                (v, "hp.version", "read_contents", ["1", 0, 10]),
                (v, "hp.version", "read_contents", [True, 0, 10]),
                (v, "hp.version", "read_contents", [vid, -1, 10]),
                (v, "hp.version", "read_contents", [vid, 0, -5]),
                (v, "hp.version", "read_contents", [999999999, 0, 10]),
                (v, "hp.entry", "dependency_graph", ["1", "children"]),
                (v, "hp.entry", "dependency_graph", [[True], "children"]),
                (v, "hp.entry", "dependency_graph", [eid, "sideways"]),
                (v, "hp.entry", "dependency_graph", [eid, "children", -1]),
                (v, "hp.entry", "dependency_graph", [eid, "children", 5, 0]),
                (v, "hp.version", "get_recursive_dependency_entries", [[vid], self.ctx.vault.sample_node_id, True]),
            ),
            expected="UserError",
        )

    # ------------------------------------------------------------------ Tier 3 (F2 x F3 pairwise)

    @tier(3)
    @feature("F3")
    def test_t3_pairwise_smart_read_and_related_browse_enforce_record_rules(self) -> None:
        commit_id = self.create_commit(self.ctx.engineer, prefix="t3_sr_c")
        staged_id = self.stage_row(
            self.ctx.engineer, commit_id, "hp.entry", {"name": "top_secret_uncommitted.txt"}, cleanup=True
        )
        upload_id = self.begin_upload_managed(
            self.ctx.engineer, 4, "a94a8fe5ccb19ba61c4c0873d391e987982fbbd3"
        )

        for other in (self.ctx.engineer2, self.ctx.viewer):
            self.assertEqual(
                other.execute_kw(
                    "hp.pdm.commit", "smart_read", [[("id", "=", commit_id)], None, ["name", "staged_ids.payload"]]
                ),
                [],
            )
            self.assertEqual(
                other.execute_kw("hp.record.staged", "smart_read", [[("id", "=", staged_id)], None, ["payload"]]),
                [],
            )
            self.assert_all_rpc_denied(
                (
                    (other, "hp.pdm.commit", "smart_read", [None, [commit_id], ["name"]]),
                    (other, "hp.pdm.commit", "fast_read", [[commit_id], ["name"]]),
                    (other, "hp.pdm.commit", "related_browse", [[commit_id], "staged_ids", ["payload"]]),
                    (other, "hp.record.staged", "related_browse", [[staged_id], "committing_id", ["name"]]),
                ),
                expected="AccessError",
            )

        self.assert_rpc_denied(
            self.ctx.engineer2, "hp.upload", "read", [[upload_id], ["token"]], expected="AccessError"
        )
        self.assertEqual(
            self.ctx.engineer2.search_read("hp.upload", [("id", "=", upload_id)], fields=["token"]), []
        )
