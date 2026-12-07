"""E2E tests for Feature F10: Core PDM Workflows, Search, Details & Status."""

from __future__ import annotations

from pathlib import Path
import time

from tests.e2e.client._helpers import (
    SharedClientTestCase,
    TINY_PNG_B64,
    assert_command_error,
    assert_read_only_file,
    assert_writable_file,
    copy_kitbot_screw_assembly,
    create_isolated_server_folder,
    login_bridge,
    make_large_payload_file,
    safe_permanent_delete,
    safe_unlink,
    seed_entry_with_version,
    sha1_of_bytes,
    sha1_of_file,
    unique_name,
    wait_file_manager_idle,
    wait_until,
)
from tests.e2e.harness.reporting import feature, tier


class TestPdmWorkflowsF10(SharedClientTestCase):
    """Tier 1 & Tier 2 tests for F10 Core PDM Workflows, Search & Status."""

    LOGIN_ROLE = "engineer"

    def setUp(self) -> None:
        super().setUp()
        self.ensure_logged_in("engineer")
        self.close_open_dialogs_best_effort()

    def _local_vault_path(self, tree_rel_path: str, file_name: str) -> Path:
        return self.client_proc.vault_dir / Path(tree_rel_path) / file_name

    @tier(1)
    @feature("F10")
    def test_get_latest_writes_readonly_file_and_matches_sha1(self) -> None:
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "f10_get_latest"
        )
        payload = b"hackpdm e2e get_latest payload bytes\nline2\n"
        fname = unique_name("part", ".txt")
        eid, _ = seed_entry_with_version(
            self.ctx.admin, dir_id, fname, self.ctx.vault.sample_types["txt"], payload
        )
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, [eid]), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        res = self.bridge.call("pdm.get_latest", {"entry_ids": [eid]}, timeout=30.0)
        self.assertIs(res.get("completedWithoutErrors"), True)

        local_file = self._local_vault_path(rel_path, fname)
        assert_read_only_file(self, local_file)
        self.assertEqual(sha1_of_file(local_file), sha1_of_bytes(payload))

    @tier(1)
    @feature("F10")
    def test_checkout_makes_writable_and_undo_checkout_releases_lock(self) -> None:
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "f10_checkout"
        )
        orig_bytes = b"initial checked-in content\n"
        fname = unique_name("co_part", ".txt")
        eid, _ = seed_entry_with_version(
            self.ctx.admin, dir_id, fname, self.ctx.vault.sample_types["txt"], orig_bytes
        )
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, [eid]), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        co_res = self.bridge.call("pdm.checkout", {"entry_ids": [eid], "latest": True}, timeout=30.0)
        self.assertIs(co_res.get("completedWithoutErrors"), True)

        local_file = self._local_vault_path(rel_path, fname)
        assert_writable_file(self, local_file)

        entry_row = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["checkout_user"]])[0]
        self.assertEqual(entry_row["checkout_user"][0], self.ctx.vault.engineer.uid)

        # Edit locally while checked out
        edited_bytes = b"edited locally before undo checkout\n"
        local_file.write_bytes(edited_bytes)

        # Default undo_checkout releases lock and keeps uncommitted local edits writable
        undo_res = self.bridge.call("pdm.undo_checkout", {"entry_ids": [eid]}, timeout=30.0)
        self.assertIs(undo_res.get("completedWithoutErrors"), True)

        entry_after = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["checkout_user"]])[0]
        self.assertFalse(entry_after["checkout_user"])
        assert_writable_file(self, local_file)
        self.assertEqual(local_file.read_bytes(), edited_bytes)

        # Check out again, edit locally, then undo_checkout with revert_local_changes=True
        co2_res = self.bridge.call("pdm.checkout", {"entry_ids": [eid], "latest": True}, timeout=30.0)
        self.assertIs(co2_res.get("completedWithoutErrors"), True)
        assert_writable_file(self, local_file)
        local_file.write_bytes(b"edited again before revert\n")

        undo_revert_res = self.bridge.call(
            "pdm.undo_checkout",
            {"entry_ids": [eid], "revert_local_changes": True},
            timeout=30.0,
        )
        self.assertIs(undo_revert_res.get("completedWithoutErrors"), True)

        entry_reverted = self.ctx.admin.execute_kw("hp.entry", "read", [[eid], ["checkout_user"]])[0]
        self.assertFalse(entry_reverted["checkout_user"])
        self.assertEqual(local_file.read_bytes(), orig_bytes)
        assert_read_only_file(self, local_file)

    @tier(1)
    @feature("F10")
    def test_commit_kitbot_solidworks_assembly_scans_dependencies(self) -> None:
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "f10_kitbot"
        )
        created_eids: list[int] = []
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, created_eids), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        local_dir = self.client_proc.vault_dir / Path(rel_path)
        assy_dst, part_dsts = copy_kitbot_screw_assembly(self.ctx.config.repo_root, local_dir)
        expected_names = {assy_dst.name, *(p.name for p in part_dsts)}

        preview = self.bridge.call("pdm.commit_preview", {"paths": [str(assy_dst)]}, timeout=30.0)
        self.assertEqual(preview.get("count"), 4)
        self.assertEqual({f["Name"] for f in preview.get("files", [])}, expected_names)

        commit_res = self.bridge.call("pdm.commit", {"paths": [str(assy_dst)]}, timeout=60.0)
        self.assertIs(commit_res.get("completedWithoutErrors"), True)

        entries = self.ctx.admin.execute_kw(
            "hp.entry",
            "search_read",
            [[("dir_id", "=", dir_id)]],
            {"fields": ["id", "name", "latest_version_id"]},
        )
        created_eids.extend(int(e["id"]) for e in entries)
        self.assertEqual({e["name"] for e in entries}, expected_names)

        by_name = {e["name"]: e for e in entries}
        assy_vid = int(by_name[assy_dst.name]["latest_version_id"][0])
        assy_ver = self.ctx.admin.execute_kw("hp.version", "read", [[assy_vid], ["child_ids"]])[0]
        child_vids = set(assy_ver.get("child_ids") or [])
        expected_part_vids = {int(by_name[p.name]["latest_version_id"][0]) for p in part_dsts}
        self.assertEqual(child_vids, expected_part_vids)

    @tier(1)
    @feature("F10")
    def test_logical_delete_show_inactive_and_restore(self) -> None:
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "f10_del_restore"
        )
        fname = unique_name("del_part", ".txt")
        eid, _ = seed_entry_with_version(
            self.ctx.admin, dir_id, fname, self.ctx.vault.sample_types["txt"], b"delete restore test\n"
        )
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, [eid]), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        del_res = self.bridge.call("pdm.delete", {"entry_ids": [eid]}, timeout=30.0)
        self.assertIs(del_res.get("completedWithoutErrors"), True)

        active_list = self.bridge.call("entries.list", {"directory_id": dir_id, "include_deleted": False})
        self.assertNotIn(eid, [r["id"] for r in active_list.get("rows", [])])

        all_list = self.bridge.call("entries.list", {"directory_id": dir_id, "include_deleted": True})
        self.assertIn(eid, [r["id"] for r in all_list.get("rows", [])])

        # Refresh tree (wait for reload to settle) and verify ShowInactive in File Manager UI
        self.bridge.call("nav.go", {"page": "HackFileManager"})
        wait_file_manager_idle(self.bridge, timeout=25.0)
        self.bridge.call("file_manager.refresh")
        time.sleep(0.25)
        wait_file_manager_idle(self.bridge, timeout=25.0)
        self.bridge.call("file_manager.open_folder", {"path": rel_path}, timeout=30.0)
        self.bridge.call("vm.set", {"vm": "HackFileManagerViewModel", "property": "ShowInactive", "value": True})
        wait_until(
            lambda: any(
                e.get("id") == eid for e in (self.bridge.call("file_manager.state", {"rows": 50}).get("entries") or [])
            ),
            timeout=15.0,
            desc="Deleted entry visible with ShowInactive=True",
        )
        self.bridge.call("vm.set", {"vm": "HackFileManagerViewModel", "property": "ShowInactive", "value": False})

        res_res = self.bridge.call("pdm.restore", {"directory_id": dir_id, "recursive": False}, timeout=30.0)
        self.assertIs(res_res.get("completedWithoutErrors"), True)
        restored_list = self.bridge.call("entries.list", {"directory_id": dir_id, "include_deleted": False})
        self.assertIn(eid, [r["id"] for r in restored_list.get("rows", [])])

    @tier(1)
    @feature("F10")
    def test_admin_permanent_delete_cascades(self) -> None:
        dir_id, _, _ = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "f10_perm_del"
        )
        fname = unique_name("purge_part", ".txt")
        eid, vid = seed_entry_with_version(
            self.ctx.admin, dir_id, fname, self.ctx.vault.sample_types["txt"], b"permanent delete cascade\n"
        )
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, [eid]), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        try:
            login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.pdm_admin)
            is_adm = self.bridge.call("pdm.is_admin")
            self.assertIs(is_adm.get("isAdmin"), True)

            res = self.bridge.call("pdm.permanent_delete", {"entry_ids": [eid]}, timeout=30.0)
            self.assertIs(res.get("deleted"), True)
            self.assertIs((res.get("outcome") or {}).get("completedWithoutErrors"), True)

            self.assertEqual(self.ctx.admin.execute_kw("hp.entry", "search", [[("id", "=", eid)]]), [])
            self.assertEqual(self.ctx.admin.execute_kw("hp.version", "search", [[("id", "=", vid)]]), [])
        finally:
            login_bridge(self.bridge, self.ctx, self.client_proc, self.ctx.vault.engineer)

    @tier(1)
    @feature("F10")
    def test_entries_details_search_and_status_pause_cancel(self) -> None:
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        arm_vid = self.ctx.vault.sample_versions["arm.sldasm"]

        history = self.bridge.call("entries.history", {"entry_id": arm_id})
        self.assertGreaterEqual(len(history), 1)
        parents = self.bridge.call("entries.parents", {"entry_id": arm_id})
        self.assertTrue(any(p.get("Name") == "frame.sldasm" for p in parents))
        children = self.bridge.call("entries.children", {"entry_id": arm_id})
        child_names = {c.get("Name") for c in children}
        self.assertEqual(child_names, {"bolt.sldprt", "plate.sldprt"})
        versions = self.bridge.call("entries.versions", {"entry_id": arm_id})
        self.assertEqual(versions[0]["Id"], arm_vid)
        props = self.bridge.call("entries.properties", {"entry_id": arm_id})
        self.assertIsInstance(props, list)

        # Preview upload (not blocked in default mode) + read back
        dir_id, _, _ = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "f10_prev"
        )
        prev_eid, prev_vid = seed_entry_with_version(
            self.ctx.admin,
            dir_id,
            unique_name("prev", ".txt"),
            self.ctx.vault.sample_types["txt"],
            b"preview test\n",
            preview_b64=TINY_PNG_B64,
        )
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, [prev_eid]), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))
        prev = self.bridge.call("entries.preview", {"version_id": prev_vid})
        self.assertIsNotNone(prev)
        self.assertTrue(prev.get("base64"))

        # Search
        s_props = self.bridge.call("search.properties")
        self.assertTrue({"PartNum", "Description", "Weight"}.issubset({p["name"] for p in s_props}))
        s_bolt = self.bridge.call("search.entries", {"file_name": "bolt", "comparer": "ilike"})
        self.assertTrue(any(r.get("name") == "bolt.sldprt" for r in s_bolt))
        s_co = self.bridge.call("search.entries", {"checked_out_to_me": True})
        self.assertTrue(any(r.get("name") == "locked_by_eng.txt" for r in s_co))

        # Status & pause/cancel controls + secret redaction
        op_status = self.bridge.call("operations.status")
        self.assertIn("state", op_status)
        self.assertIs(self.bridge.call("operations.toggle_pause").get("toggled"), True)
        self.assertIs(self.bridge.call("operations.toggle_pause").get("toggled"), True)
        self.assertIs(self.bridge.call("operations.cancel", {"silent": True}).get("cancelRequested"), True)

        tail = self.bridge.call("logs.tail", {"lines": 200})
        joined = "\n".join(tail.get("lines") or [])
        self.assertNotIn(self.ctx.vault.engineer.password, joined)

    @tier(2)
    @feature("F10")
    def test_checkout_already_checked_out_by_other_fails(self) -> None:
        other_eid = self.ctx.vault.sample_entries["locked_by_other"]
        res = self.bridge.call(
            "pdm.checkout",
            {"entry_ids": [other_eid], "latest": False},
            raise_on_failure=False,
        )
        row = self.ctx.admin.execute_kw("hp.entry", "read", [[other_eid], ["checkout_user"]])[0]
        self.assertEqual(
            row["checkout_user"][0],
            self.ctx.vault.engineer2.uid,
            "Checkout by another engineer must not steal lock",
        )
        if res.get("ok"):
            val = res.get("value") or {}
            log_text = " ".join(str(x) for x in (val.get("log") or []))
            self.assertTrue(
                val.get("hadErrors")
                or not val.get("completedWithoutErrors")
                or "locked" in log_text.lower()
                or "checked out" in log_text.lower(),
                f"Expected checkout conflict indication, got {val!r}",
            )

    @tier(2)
    @feature("F10")
    def test_non_admin_permanent_delete_rejected(self) -> None:
        dir_id, _, _ = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "f10_nonadmin_del"
        )
        eid, _ = seed_entry_with_version(
            self.ctx.admin,
            dir_id,
            unique_name("keep_me", ".txt"),
            self.ctx.vault.sample_types["txt"],
            b"must not be purged by engineer\n",
        )
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, [eid]), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        self.assertIs(self.bridge.call("pdm.is_admin").get("isAdmin"), False)
        res = self.bridge.call(
            "pdm.permanent_delete",
            {"entry_ids": [eid]},
            raise_on_failure=False,
            timeout=30.0,
        )
        if res.get("ok"):
            self.assertIs((res.get("value") or {}).get("deleted"), False)
        still_there = self.ctx.admin.execute_kw("hp.entry", "search", [[("id", "=", eid)]])
        self.assertEqual(still_there, [eid])

    @tier(2)
    @feature("F10")
    def test_commit_filtered_and_unregistered_extension_rejected(self) -> None:
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "f10_filter_rej"
        )
        self.addCleanup(lambda: safe_unlink(self.ctx.admin, "hp.directory", [dir_id]))

        local_dir = self.client_proc.vault_dir / Path(rel_path)
        local_dir.mkdir(parents=True, exist_ok=True)
        locked_file = local_dir / "~$ignored_lock.txt"
        locked_file.write_text("lock", encoding="utf-8")
        unknown_file = local_dir / "bad_ext.xyz_unregistered"
        unknown_file.write_text("unknown", encoding="utf-8")

        # Name-filtered file (~$*) and unregistered extension (.xyz_unregistered) must be rejected without creating hp.entry rows
        for bad_path in (locked_file, unknown_file):
            res = self.bridge.call("pdm.commit", {"paths": [str(bad_path)]}, raise_on_failure=False)
            if res.get("ok"):
                val = res.get("value") or {}
                self.assertTrue(
                    val.get("committed") is False
                    or val.get("completedWithoutErrors") is False
                    or val.get("hadErrors"),
                    f"Expected commit of {bad_path.name} to be rejected, got {val!r}",
                )
            else:
                self.assertEqual((res.get("error") or {}).get("code"), "invalid_arguments")

        rows = self.ctx.admin.execute_kw("hp.entry", "search", [[("dir_id", "=", dir_id)]])
        self.assertEqual(rows, [])

    @tier(2)
    @feature("F10")
    def test_commit_path_outside_vault_rejected(self) -> None:
        assert_command_error(
            self,
            lambda: self.bridge.call("pdm.commit", {"paths": ["/etc/hosts"]}),
            "invalid_arguments",
        )
        assert_command_error(
            self,
            lambda: self.bridge.call("pdm.commit_preview", {"paths": ["/etc/hosts"]}),
            "invalid_arguments",
        )

    @tier(2)
    @feature("F10")
    def test_large_file_over_8mib_chunked_commit_and_download(self) -> None:
        dir_id, _, rel_path = create_isolated_server_folder(
            self.ctx.admin, self.ctx.vault.projects_dir_id, "f10_large_8mib"
        )
        created_eids: list[int] = []
        self.addCleanup(lambda: (safe_permanent_delete(self.ctx.admin, created_eids), safe_unlink(self.ctx.admin, "hp.directory", [dir_id])))

        local_dir = self.client_proc.vault_dir / Path(rel_path)
        large_name = unique_name("large_chunk", ".txt")
        large_dst = make_large_payload_file(local_dir, filename=large_name, size_bytes=9_600_000)
        expected_size = large_dst.stat().st_size
        self.assertGreater(expected_size, 8 * 1024 * 1024)
        expected_sha1 = sha1_of_file(large_dst)

        commit_res = self.bridge.call("pdm.commit", {"paths": [str(large_dst)]}, timeout=120.0)
        self.assertIs(commit_res.get("completedWithoutErrors"), True)

        entries = self.ctx.admin.execute_kw(
            "hp.entry",
            "search_read",
            [[("dir_id", "=", dir_id), ("name", "=", large_name)]],
            {"fields": ["id", "latest_version_id"]},
        )
        self.assertEqual(len(entries), 1)
        eid = int(entries[0]["id"])
        created_eids.append(eid)

        # Remove local file and download fresh via chunked Get Latest
        large_dst.unlink()
        self.assertFalse(large_dst.exists())

        dl_res = self.bridge.call("pdm.get_latest", {"entry_ids": [eid]}, timeout=120.0)
        self.assertIs(dl_res.get("completedWithoutErrors"), True)
        assert_read_only_file(self, large_dst)
        self.assertEqual(large_dst.stat().st_size, expected_size)
        self.assertEqual(sha1_of_file(large_dst), expected_sha1)

    @tier(2)
    @feature("F10")
    def test_search_invalid_property_id_or_operator_rejected_and_logs_redact_secrets(self) -> None:
        empty_hits = self.bridge.call(
            "search.entries",
            {
                "file_name": "a",
                "properties": [{"property_id": 9999999, "operator": "Equal", "value": "x"}],
            },
        )
        self.assertEqual(empty_hits, [])
        assert_command_error(
            self,
            lambda: self.bridge.call(
                "search.entries",
                {
                    "file_name": "a",
                    "properties": [{"property_id": 1, "operator": "not_an_operator", "value": "x"}],
                },
            ),
            "invalid_arguments",
        )

        # S4-02: invalid MaxResults surfaces validation feedback without crashing
        self.bridge.call("vm.set", {"vm": "SearchOdooViewModel", "property": "MaxResults", "value": "0"})
        self.bridge.call(
            "vm.invoke",
            {"vm": "SearchOdooViewModel", "command": "Search", "wait": False, "dialogs": "show"},
        )
        dlgs = wait_until(lambda: self.bridge.call("dialogs.list") or None, timeout=10.0, desc="Search MaxResults dialog")
        self.assertIn("Max Results", dlgs[0]["message"])
        self.bridge.call("dialogs.respond", {"id": dlgs[0]["id"], "result": "OK"})
        self.bridge.call("vm.set", {"vm": "SearchOdooViewModel", "property": "MaxResults", "value": "100"})

        # Verify secret redaction in session.status, config.get, logs.tail
        eng_pw = self.ctx.vault.engineer.password
        st = self.bridge.call("session.status")
        cfg = self.bridge.call("config.get")
        tail = self.bridge.call("logs.tail", {"lines": 300})
        self.assertNotIn(eng_pw, str(st))
        self.assertNotIn(eng_pw, str(cfg))
        self.assertNotIn(eng_pw, "\n".join(tail.get("lines") or []))
