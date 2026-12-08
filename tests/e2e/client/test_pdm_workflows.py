"""E2E tests for Feature F10: Core PDM Workflows, Search, Details & Status."""

from __future__ import annotations

from pathlib import Path
import time

from tests.e2e.client._helpers import (
    TINY_PNG_B64,
    SharedClientTestCase,
    copy_kitbot_screw_assembly,
    make_large_payload_file,
    sha1_of_bytes,
    sha1_of_file,
    unique_name,
    wait_until,
)
from tests.e2e.harness.reporting import feature, tier


class TestPdmWorkflowsF10(SharedClientTestCase):
    """Tier 1 & Tier 2 tests for F10 Core PDM Workflows, Search & Status."""

    LOGIN_ROLE = "engineer"

    def _local_vault_path(self, tree_rel_path: str, file_name: str) -> Path:
        return self.client_proc.vault_dir / Path(tree_rel_path) / file_name

    def _entry_ids(self, dir_id: int, *, include_deleted: bool = False) -> list[int]:
        rows = self.bridge.call("entries.list", {"directory_id": dir_id, "include_deleted": include_deleted})
        return [r["id"] for r in rows.get("rows", [])]

    @tier(1)
    @feature("F10")
    def test_get_latest_writes_readonly_file_and_matches_sha1(self) -> None:
        dir_id, rel_path, tracked = self.isolated_folder("f10_get_latest")
        payload = b"hackpdm e2e get_latest payload bytes\nline2\n"
        fname = unique_name("part", ".txt")
        eid, _ = self.seed_managed_entry(dir_id, fname, payload, tracked_eids=tracked)

        self.pdm_ok("pdm.get_latest", {"entry_ids": [eid]})
        local_file = self._local_vault_path(rel_path, fname)
        self.assert_read_only(local_file)
        self.assertEqual(sha1_of_file(local_file), sha1_of_bytes(payload))

    @tier(1)
    @feature("F10")
    def test_checkout_makes_writable_and_undo_checkout_releases_lock(self) -> None:
        dir_id, rel_path, tracked = self.isolated_folder("f10_checkout")
        orig_bytes = b"initial checked-in content\n"
        fname = unique_name("co_part", ".txt")
        eid, _ = self.seed_managed_entry(dir_id, fname, orig_bytes, tracked_eids=tracked)

        self.pdm_ok("pdm.checkout", {"entry_ids": [eid], "latest": True})
        local_file = self._local_vault_path(rel_path, fname)
        self.assert_writable(local_file)
        self.assertEqual(self.ctx.admin.read_m2o_id("hp.entry", eid, "checkout_user"), self.ctx.vault.engineer.uid)

        edited_bytes = b"edited locally before undo checkout\n"
        local_file.write_bytes(edited_bytes)
        self.pdm_ok("pdm.undo_checkout", {"entry_ids": [eid]})
        self.assertFalse(self.ctx.admin.read_field("hp.entry", eid, "checkout_user"))
        self.assert_writable(local_file)
        self.assertEqual(local_file.read_bytes(), edited_bytes)

        self.pdm_ok("pdm.checkout", {"entry_ids": [eid], "latest": True})
        self.assert_writable(local_file)
        local_file.write_bytes(b"edited again before revert\n")
        self.pdm_ok("pdm.undo_checkout", {"entry_ids": [eid], "revert_local_changes": True})
        self.assertFalse(self.ctx.admin.read_field("hp.entry", eid, "checkout_user"))
        self.assertEqual(local_file.read_bytes(), orig_bytes)
        self.assert_read_only(local_file)

    @tier(1)
    @feature("F10")
    def test_commit_kitbot_solidworks_assembly_scans_dependencies(self) -> None:
        dir_id, rel_path, tracked = self.isolated_folder("f10_kitbot")
        assy_dst, part_dsts = copy_kitbot_screw_assembly(
            self.ctx.config.repo_root, self.client_proc.vault_dir / Path(rel_path)
        )
        expected_names = {assy_dst.name, *(p.name for p in part_dsts)}

        preview = self.bridge.call("pdm.commit_preview", {"paths": [str(assy_dst)]}, timeout=30.0)
        self.assertEqual(preview.get("count"), 4)
        self.assertEqual({f["Name"] for f in preview.get("files", [])}, expected_names)

        self.pdm_ok("pdm.commit", {"paths": [str(assy_dst)]}, timeout=60.0)
        entries = self.ctx.admin.search_read(
            "hp.entry", [("dir_id", "=", dir_id)], fields=["id", "name", "latest_version_id"]
        )
        tracked.extend(int(e["id"]) for e in entries)
        self.assertEqual({e["name"] for e in entries}, expected_names)

        by_name = {e["name"]: e for e in entries}
        assy_vid = int(by_name[assy_dst.name]["latest_version_id"][0])
        child_vids = set(self.ctx.admin.read_one("hp.version", assy_vid, ["child_ids"]).get("child_ids") or [])
        self.assertEqual(child_vids, {int(by_name[p.name]["latest_version_id"][0]) for p in part_dsts})

    @tier(1)
    @feature("F10")
    def test_logical_delete_show_inactive_and_restore(self) -> None:
        dir_id, rel_path, tracked = self.isolated_folder("f10_del_restore")
        eid, _ = self.seed_managed_entry(
            dir_id, unique_name("del_part", ".txt"), b"delete restore test\n", tracked_eids=tracked
        )
        self.pdm_ok("pdm.delete", {"entry_ids": [eid]})
        self.assertNotIn(eid, self._entry_ids(dir_id, include_deleted=False))
        self.assertIn(eid, self._entry_ids(dir_id, include_deleted=True))

        self.bridge.call("nav.go", {"page": "HackFileManager"})
        self.wait_fm_idle(timeout=25.0)
        self.bridge.call("file_manager.refresh")
        time.sleep(0.25)
        self.wait_fm_idle(timeout=25.0)
        self.bridge.call("file_manager.open_folder", {"path": rel_path}, timeout=30.0)
        self.bridge.vm_set("HackFileManagerViewModel", "ShowInactive", True)
        wait_until(
            lambda: any(
                e.get("id") == eid for e in (self.bridge.call("file_manager.state", {"rows": 50}).get("entries") or [])
            ),
            timeout=15.0, desc="Deleted entry visible with ShowInactive=True",
        )
        self.bridge.vm_set("HackFileManagerViewModel", "ShowInactive", False)

        self.pdm_ok("pdm.restore", {"directory_id": dir_id, "recursive": False})
        self.assertIn(eid, self._entry_ids(dir_id, include_deleted=False))

    @tier(1)
    @feature("F10")
    def test_admin_permanent_delete_cascades(self) -> None:
        dir_id, _, tracked = self.isolated_folder("f10_perm_del")
        eid, vid = self.seed_managed_entry(
            dir_id, unique_name("purge_part", ".txt"), b"permanent delete cascade\n", tracked_eids=tracked
        )
        try:
            self.login_as("pdm_admin")
            self.assertIs(self.bridge.call("pdm.is_admin").get("isAdmin"), True)
            res = self.admin_purge_and_verify(eid, (("hp.entry", eid), ("hp.version", vid)), login=False)
            self.assertIs((res.get("outcome") or {}).get("completedWithoutErrors"), True)
        finally:
            self.login_as("engineer")

    @tier(1)
    @feature("F10")
    def test_entries_details_search_and_status_pause_cancel(self) -> None:
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        arm_vid = self.ctx.vault.sample_versions["arm.sldasm"]

        self.assertGreaterEqual(len(self.bridge.call("entries.history", {"entry_id": arm_id})), 1)
        parents = self.bridge.call("entries.parents", {"entry_id": arm_id})
        children = self.bridge.call("entries.children", {"entry_id": arm_id})
        self.assertTrue(any(p.get("Name") == "frame.sldasm" for p in parents))
        self.assertEqual({c.get("Name") for c in children}, {"bolt.sldprt", "plate.sldprt"})
        self.assertEqual(self.bridge.call("entries.versions", {"entry_id": arm_id})[0]["Id"], arm_vid)
        self.assertIsInstance(self.bridge.call("entries.properties", {"entry_id": arm_id}), list)

        dir_id, _, tracked = self.isolated_folder("f10_prev")
        _, prev_vid = self.seed_managed_entry(
            dir_id, unique_name("prev", ".txt"), b"preview test\n", tracked_eids=tracked, preview_b64=TINY_PNG_B64
        )
        prev = self.bridge.call("entries.preview", {"version_id": prev_vid})
        self.assertIsNotNone(prev)
        self.assertTrue(prev.get("base64"))

        prop_names = {p["name"] for p in self.bridge.call("search.properties")}
        self.assertTrue({"PartNum", "Description", "Weight"}.issubset(prop_names))
        s_bolt = self.bridge.call("search.entries", {"file_name": "bolt", "comparer": "ilike"})
        self.assertTrue(any(r.get("name") == "bolt.sldprt" for r in s_bolt))
        s_co = self.bridge.call("search.entries", {"checked_out_to_me": True})
        self.assertTrue(any(r.get("name") == "locked_by_eng.txt" for r in s_co))

        self.assertIn("state", self.bridge.call("operations.status"))
        self.assertIs(self.bridge.call("operations.toggle_pause").get("toggled"), True)
        self.assertIs(self.bridge.call("operations.toggle_pause").get("toggled"), True)
        self.assertIs(self.bridge.call("operations.cancel", {"silent": True}).get("cancelRequested"), True)
        self.assertNotIn(self.ctx.vault.engineer.password, self.read_log_tail(lines=200))

    @tier(2)
    @feature("F10")
    def test_checkout_already_checked_out_by_other_fails(self) -> None:
        other_eid = self.ctx.vault.sample_entries["locked_by_other"]
        res = self.bridge.call("pdm.checkout", {"entry_ids": [other_eid], "latest": False}, raise_on_failure=False)
        self.assertEqual(
            self.ctx.admin.read_m2o_id("hp.entry", other_eid, "checkout_user"),
            self.ctx.vault.engineer2.uid,
            "Checkout by another engineer must not steal lock",
        )
        if res.get("ok"):
            val = res.get("value") or {}
            log_text = " ".join(str(x) for x in (val.get("log") or [])).lower()
            has_conflict = (
                val.get("hadErrors") or not val.get("completedWithoutErrors")
                or "locked" in log_text or "checked out" in log_text
            )
            self.assertTrue(has_conflict, f"Expected checkout conflict indication, got {val!r}")

    @tier(2)
    @feature("F10")
    def test_non_admin_permanent_delete_rejected(self) -> None:
        dir_id, _, tracked = self.isolated_folder("f10_nonadmin_del")
        eid, _ = self.seed_managed_entry(
            dir_id, unique_name("keep_me", ".txt"), b"must not be purged by engineer\n", tracked_eids=tracked
        )
        self.assertIs(self.bridge.call("pdm.is_admin").get("isAdmin"), False)
        self.assert_non_admin_purge_rejected(eid)
        self.assertEqual(self.ctx.admin.search("hp.entry", [("id", "=", eid)]), [eid])

    @tier(2)
    @feature("F10")
    def test_commit_filtered_and_unregistered_extension_rejected(self) -> None:
        dir_id, rel_path, _ = self.isolated_folder("f10_filter_rej")
        local_dir = self.client_proc.vault_dir / Path(rel_path)
        local_dir.mkdir(parents=True, exist_ok=True)
        locked_file = local_dir / "~$ignored_lock.txt"
        locked_file.write_text("lock", encoding="utf-8")
        unknown_file = local_dir / "bad_ext.xyz_unregistered"
        unknown_file.write_text("unknown", encoding="utf-8")

        for bad_path in (locked_file, unknown_file):
            res = self.bridge.call("pdm.commit", {"paths": [str(bad_path)]}, raise_on_failure=False)
            if res.get("ok"):
                val = res.get("value") or {}
                self.assertTrue(
                    val.get("committed") is False or val.get("completedWithoutErrors") is False or val.get("hadErrors"),
                    f"Expected commit of {bad_path.name} to be rejected, got {val!r}",
                )
            else:
                self.assertEqual((res.get("error") or {}).get("code"), "invalid_arguments")
        self.assertEqual(self.ctx.admin.search("hp.entry", [("dir_id", "=", dir_id)]), [])

    @tier(2)
    @feature("F10")
    def test_commit_path_outside_vault_rejected(self) -> None:
        self.assert_cmds_error((
            ("pdm.commit", {"paths": ["/etc/hosts"]}),
            ("pdm.commit_preview", {"paths": ["/etc/hosts"]}),
        ), "invalid_arguments")

    @tier(2)
    @feature("F10")
    def test_large_file_over_8mib_chunked_commit_and_download(self) -> None:
        dir_id, rel_path, tracked = self.isolated_folder("f10_large_8mib")
        large_name = unique_name("large_chunk", ".txt")
        large_dst = make_large_payload_file(
            self.client_proc.vault_dir / Path(rel_path), filename=large_name, size_bytes=9_600_000
        )
        expected_size = large_dst.stat().st_size
        expected_sha1 = sha1_of_file(large_dst)
        self.assertGreater(expected_size, 8 * 1024 * 1024)

        self.pdm_ok("pdm.commit", {"paths": [str(large_dst)]}, timeout=120.0)
        eid, _ = self.find_managed_entry(dir_id, large_name, tracked_eids=tracked)
        large_dst.unlink()
        self.assertFalse(large_dst.exists())
        self.pdm_ok("pdm.get_latest", {"entry_ids": [eid]}, timeout=120.0)
        self.assert_read_only(large_dst)
        self.assertEqual(large_dst.stat().st_size, expected_size)
        self.assertEqual(sha1_of_file(large_dst), expected_sha1)

    @tier(2)
    @feature("F10")
    def test_search_invalid_property_id_or_operator_rejected_and_logs_redact_secrets(self) -> None:
        self.assertEqual(
            self.bridge.call(
                "search.entries",
                {"file_name": "a", "properties": [{"property_id": 9999999, "operator": "Equal", "value": "x"}]},
            ),
            [],
        )
        self.assert_cmd_error(
            lambda: self.bridge.call(
                "search.entries",
                {"file_name": "a", "properties": [{"property_id": 1, "operator": "not_an_operator", "value": "x"}]},
            ),
            "invalid_arguments",
        )
        self.bridge.vm_set("SearchOdooViewModel", "MaxResults", "0")
        self.bridge.vm_invoke("SearchOdooViewModel", "Search", wait=False, dialogs="show")
        dlg = self.wait_dialog_respond("OK", desc="Search MaxResults dialog")
        self.assertIn("Max Results", dlg["message"])
        self.bridge.vm_set("SearchOdooViewModel", "MaxResults", "100")
        self.assert_secrets_redacted(self.ctx.vault.engineer.password)
