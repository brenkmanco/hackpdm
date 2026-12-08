"""E2E tests for Features F8 (Dependency Graph & N-01) and F9 (File Manager Async UI & Responsiveness)."""

from __future__ import annotations

from tests.e2e.client._helpers import (
    SharedClientTestCase,
    assert_command_error,
    assert_commands_error,
    assert_png_screenshot,
    create_isolated_server_folder,
    get_e2e_context,
    nav_wait_vm,
    open_graph_with_root,
    read_log_tail,
    run_responsive,
    safe_permanent_delete,
    safe_unlink,
    seed_bulk_entries,
    select_theme_preset,
    wait_file_manager_idle,
    wait_graph_idle,
    wait_settings_json,
    wait_until,
)
from tests.e2e.harness.reporting import feature, tier


_GRAPH_VM = "DependencyGraphViewModel"
_FM_VM = "HackFileManagerViewModel"


class TestDependencyGraphF8(SharedClientTestCase):
    """Tier 1 & Tier 2 tests for F8 Dependency Graph View & N-01."""

    LOGIN_ROLE = "engineer"

    def _assert_graph_selection_and_details(self, shown: dict, entry_id: int, node_name: str) -> None:
        self.assertEqual(self.bridge.vm_get(_GRAPH_VM, "Roots")["items"], [entry_id])
        status_text = self.bridge.vm_get(_GRAPH_VM, "StatusText")
        self.assertNotIn("0 selected", status_text.lower())
        self.assertTrue(status_text.lower().startswith("1 selected"), f"Unexpected StatusText: {status_text!r}")

        node = next(n for n in shown["Nodes"] if n.get("Name") == node_name)
        self.bridge.vm_call(_GRAPH_VM, "ShowDetailsAsync", [node, {"A": 255, "R": 59, "G": 130, "B": 246}])
        wait_until(
            lambda: self.bridge.vm_get(_GRAPH_VM, "IsDetailsOpen") is True,
            timeout=10.0,
            desc=f"Detail panel open for {node_name}",
        )
        self.assertEqual((self.bridge.vm_get(_GRAPH_VM, "DetailNode") or {}).get("Name"), node_name)
        self.assertIn(node_name, self.bridge.vm_get(_GRAPH_VM, "DetailsText"))

    @tier(1)
    @feature("F8")
    def test_graph_load_children_direction(self) -> None:
        e = self.ctx.vault.sample_entries
        frame_id = e["frame.sldasm"]
        graph = self.bridge.call("graph.load", {"entry_ids": [frame_id], "direction": "Children"})
        self.assertEqual(graph.get("Roots"), [frame_id])
        self.assertEqual(
            {n.get("Name") for n in graph.get("Nodes", [])},
            {"frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt"},
        )
        edges = {(ed.get("Parent"), ed.get("Child")) for ed in graph.get("Edges", [])}
        self.assertTrue(
            {
                (frame_id, e["arm.sldasm"]),
                (frame_id, e["bolt.sldprt"]),
                (e["arm.sldasm"], e["bolt.sldprt"]),
                (e["arm.sldasm"], e["plate.sldprt"]),
            }.issubset(edges)
        )

    @tier(1)
    @feature("F8")
    def test_graph_load_parents_and_both_directions(self) -> None:
        e = self.ctx.vault.sample_entries
        parents_graph = self.bridge.call("graph.load", {"entry_ids": [e["bolt.sldprt"]], "direction": "Parents"})
        self.assertEqual(
            {n.get("Name") for n in parents_graph.get("Nodes", [])},
            {"bolt.sldprt", "arm.sldasm", "frame.sldasm", "frame.slddrw"},
        )
        both_graph = self.bridge.call("graph.load", {"entry_ids": [e["arm.sldasm"]], "direction": "Both"})
        self.assertEqual(
            {n.get("Name") for n in both_graph.get("Nodes", [])},
            {"bolt.sldprt", "plate.sldprt", "arm.sldasm", "frame.sldasm", "frame.slddrw"},
        )

    @tier(1)
    @feature("F8")
    def test_dependency_graph_view_open_folder_select_and_details(self) -> None:
        self.bridge.call(
            "file_manager.open_folder", {"path": "Projects/Assembly", "file_name": "frame.sldasm"}, timeout=30.0
        )
        self.bridge.call("file_manager.action", {"action": "ShowSelectedInGraph"}, timeout=20.0)
        wait_until(
            lambda: self.bridge.call("nav.current").get("page") == "DependencyGraphView",
            timeout=10.0,
            desc="Navigated to DependencyGraphView",
        )
        wait_graph_idle(self.bridge, timeout=20.0)
        shown = wait_until(
            lambda: (lambda g: g if len((g or {}).get("Nodes") or []) >= 4 else None)(
                self.bridge.vm_get(_GRAPH_VM, "ShownGraph")
            ),
            timeout=15.0,
            desc="ShownGraph populated for frame.sldasm",
        )
        shown_names = {n.get("Name") for n in shown.get("Nodes", [])}
        self.assertTrue({"frame.sldasm", "arm.sldasm"}.issubset(shown_names))
        self.assertGreaterEqual(self.bridge.vm_get(_GRAPH_VM, "Entries").get("total", 0), 5)

        self._assert_graph_selection_and_details(shown, self.ctx.vault.sample_entries["frame.sldasm"], "frame.sldasm")
        self.bridge.vm_call(_GRAPH_VM, "SetSelectedDetailTab", ["Dependents", True])
        wait_until(
            lambda: (self.bridge.vm_get(_GRAPH_VM, "ChildRows") or {}).get("total", 0) >= 2,
            timeout=10.0,
            desc="DependencyGraphViewModel ChildRows populated for frame.sldasm",
        )

    @tier(1)
    @feature("F8")
    def test_dependency_graph_atomic_theme_and_form_update_n01(self) -> None:
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        open_graph_with_root(self.bridge, arm_id, direction="Both")
        self.assertEqual(len(self.bridge.vm_get(_GRAPH_VM, "ShownGraph").get("Nodes", [])), 5)

        # Switch theme palette & form in Settings, then return to DependencyGraph (N-01)
        select_theme_preset(self.bridge, "navy", "fancy")
        open_graph_with_root(self.bridge, arm_id, direction="Both")
        after_shown = self.bridge.vm_get(_GRAPH_VM, "ShownGraph")
        self.assertEqual(len(after_shown.get("Nodes", [])), 5)
        self._assert_graph_selection_and_details(after_shown, arm_id, "arm.sldasm")

        shot_path = self.client_proc.isolated_home / "screenshots" / "graph_n01.png"
        shot = self.bridge.call("ui.screenshot", {"save_path": str(shot_path), "include_data": True})
        assert_png_screenshot(self, shot, shot_path)

    @tier(1)
    @feature("F8")
    def test_dependency_graph_off_ui_thread_load_non_blocking(self) -> None:
        frame_id = self.ctx.vault.sample_entries["frame.sldasm"]

        def _workload() -> dict:
            open_graph_with_root(self.bridge, frame_id, direction="Children")
            self.bridge.vm_set(_GRAPH_VM, "Direction", "Both")
            wait_graph_idle(self.bridge, timeout=20.0)
            return self.bridge.vm_get(_GRAPH_VM, "ShownGraph")

        shown, _ = run_responsive(self, self.bridge, _workload, desc="DependencyGraph load", check_errors=True)
        self.assertGreaterEqual(len(shown.get("Nodes", [])), 5)

    @tier(2)
    @feature("F8")
    def test_graph_load_leaf_and_nonexistent_entry(self) -> None:
        bolt_id = self.ctx.vault.sample_entries["bolt.sldprt"]
        leaf = self.bridge.call("graph.load", {"entry_ids": [bolt_id], "direction": "Children"})
        self.assertEqual([n["Id"] for n in leaf.get("Nodes", [])], [bolt_id])
        self.assertEqual(leaf.get("Edges"), [])

        missing = self.bridge.call(
            "graph.load", {"entry_ids": [9999999], "direction": "Children"}, raise_on_failure=False
        )
        if missing.get("ok"):
            self.assertEqual(missing["value"].get("Nodes"), [])
        else:
            self.assertIn((missing.get("error") or {}).get("code"), ("not_found", "server_error", "invalid_arguments"))

    @tier(2)
    @feature("F8")
    def test_graph_load_invalid_direction_and_empty_ids_rejected(self) -> None:
        frame_id = self.ctx.vault.sample_entries["frame.sldasm"]
        assert_commands_error(
            self,
            self.bridge,
            (
                ("graph.load", {"entry_ids": [], "direction": "Children"}),
                ("graph.load", {"entry_ids": [frame_id], "direction": "Sideways"}),
            ),
            "invalid_arguments",
        )

    @tier(2)
    @feature("F8")
    def test_graph_show_paths_to_and_full_graph_reset(self) -> None:
        frame_id = self.ctx.vault.sample_entries["frame.sldasm"]
        plate_id = self.ctx.vault.sample_entries["plate.sldprt"]
        open_graph_with_root(self.bridge, frame_id, direction="Children")

        self.bridge.vm_call(_GRAPH_VM, "ShowPathsTo", [[plate_id]])
        wait_until(lambda: self.bridge.vm_get(_GRAPH_VM, "IsPathFocused") is True, timeout=10.0, desc="IsPathFocused")
        focused_names = {n.get("Name") for n in self.bridge.vm_get(_GRAPH_VM, "ShownGraph").get("Nodes", [])}
        self.assertTrue({"frame.sldasm", "plate.sldprt"}.issubset(focused_names))

        self.bridge.vm_invoke(_GRAPH_VM, "ShowFullGraph", wait=True)
        wait_until(
            lambda: self.bridge.vm_get(_GRAPH_VM, "IsPathFocused") is False, timeout=10.0, desc="IsPathFocused cleared"
        )

    @tier(2)
    @feature("F8")
    def test_graph_theme_switch_does_not_leak_handlers_on_leave(self) -> None:
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        open_graph_with_root(self.bridge, arm_id, direction="Children")

        for palette_idx in (1, 2, 3, 1):
            nav_wait_vm(self.bridge, "Settings", "ThemeEditorViewModel")
            self.bridge.vm_set("ThemeEditorViewModel", "SelectedPaletteIndex", palette_idx)
            self.bridge.call("nav.go", {"page": "DependencyGraph"})

        open_graph_with_root(self.bridge, arm_id, direction="Both")
        joined = read_log_tail(self.bridge, lines=100)
        self.assertNotIn("ObjectDisposedException", joined)
        self.assertNotIn("Unhandled", joined)

    @tier(2)
    @feature("F8")
    def test_graph_deleted_entry_excluded_or_handled(self) -> None:
        del_id = self.ctx.vault.sample_entries["deleted"]
        res = self.bridge.call("graph.load", {"entry_ids": [del_id], "direction": "Children"}, raise_on_failure=False)
        if res.get("ok"):
            nodes = (res.get("value") or {}).get("Nodes") or []
            self.assertIsInstance(nodes, list)
            self.assertTrue(
                nodes == [] or all(n.get("Id") != del_id or n.get("Deleted") is True for n in nodes),
                f"Deleted entry {del_id} appeared as active non-deleted node in graph: {nodes!r}",
            )
        else:
            self.assertIn((res.get("error") or {}).get("code"), ("not_found", "server_error", "invalid_arguments"))


class TestFileManagerAsyncF9(SharedClientTestCase):
    """Tier 1 & Tier 2 tests for F9 File Manager Async UI & Non-Blocking Loading."""

    LOGIN_ROLE = "engineer"

    bulk_dir_id: int
    bulk_dir_name: str
    bulk_dir_path: str
    bulk_entry_ids: list[int]

    @classmethod
    def setUpClass(cls) -> None:
        # Seed the 150-entry folder BEFORE SharedClientTestCase starts/logs in
        # so the folder tree includes it cleanly on initial load.
        ctx = get_e2e_context()
        cls.bulk_dir_id, cls.bulk_dir_name, cls.bulk_dir_path = create_isolated_server_folder(
            ctx.admin, ctx.vault.projects_dir_id, "f9_bulk_150"
        )
        cls.bulk_entry_ids = seed_bulk_entries(
            ctx.admin, cls.bulk_dir_id, ctx.vault.sample_types["txt"], count=150, prefix="bulk_part"
        )
        super().setUpClass()

    @classmethod
    def tearDownClass(cls) -> None:
        try:
            super().tearDownClass()
        finally:
            safe_permanent_delete(cls.ctx.admin, getattr(cls, "bulk_entry_ids", []))
            if getattr(cls, "bulk_dir_id", None):
                safe_unlink(cls.ctx.admin, "hp.directory", [cls.bulk_dir_id])

    def _open_bulk(self) -> dict:
        return self.bridge.call(
            "file_manager.open_folder", {"path": self.bulk_dir_path, "timeout_ms": 60000}, timeout=65.0
        )

    @tier(1)
    @feature("F9")
    def test_file_manager_large_folder_async_load_non_blocking(self) -> None:
        opened, _ = run_responsive(
            self, self.bridge, self._open_bulk, desc="opening 150-entry folder", check_errors=True
        )
        self.assertIs(opened.get("loaded"), True)
        self.assertEqual(opened.get("entryCount"), 150)

    @tier(1)
    @feature("F9")
    def test_file_manager_sort_entries_async_non_blocking(self) -> None:
        self._open_bulk()

        def _sort_twice() -> tuple[dict, dict]:
            self.bridge.vm_call(_FM_VM, "SortEntriesAsync", ["Name", True], timeout=20.0)
            st_desc = self.bridge.call("file_manager.state", {"rows": 10})
            self.bridge.vm_call(_FM_VM, "SortEntriesAsync", ["Name", False], timeout=20.0)
            return st_desc, self.bridge.call("file_manager.state", {"rows": 10})

        (st_desc, st_asc), _ = run_responsive(self, self.bridge, _sort_twice, desc="SortEntriesAsync")
        desc_names = [e["name"] for e in st_desc["entries"]]
        asc_names = [e["name"] for e in st_asc["entries"]]
        self.assertEqual(desc_names, sorted(desc_names, reverse=True))
        self.assertEqual(asc_names, sorted(asc_names))
        self.assertEqual(st_asc["sort"], {"Field": "Name", "Descending": False})

    @tier(1)
    @feature("F9")
    def test_file_manager_grouped_and_flat_modes_with_batch_selection(self) -> None:
        self._open_bulk()
        target_names = [f"bulk_part_{i:04d}.txt" for i in range(10)]

        def _group_and_select() -> tuple[dict, dict]:
            self.bridge.vm_set(_FM_VM, "IsGroupingEnabled", True)
            self.bridge.vm_invoke(_FM_VM, "GroupBy", parameter="Status", wait=True)
            sel1 = self.bridge.call("file_manager.select_entries", {"names": target_names})
            self.bridge.vm_set(_FM_VM, "IsGroupingEnabled", False)
            return sel1, self.bridge.call("file_manager.state", {"rows": 5})

        (sel1, st2), _ = run_responsive(self, self.bridge, _group_and_select, desc="grouped batch select")
        self.assertEqual(len(sel1.get("selected", [])), 10)
        self.assertEqual(sel1.get("missing"), [])
        self.assertIs(st2.get("IsGroupingEnabled"), False)

        # Verify File Manager column setup in flat mode (OdooEntryList + settings.json ColumnSettings)
        self.assertTrue(self.bridge.call("ui.find", {"name": "OdooEntryList"}), "Expected OdooEntryList visible")

        def _col_cfg(raw: dict) -> dict | None:
            col = (raw.get("UiConfig") or {}).get("ColumnSettings") or {}
            if col.get("GroupingEnabled") is False and (col.get("GroupBy") or {}).get("FieldName") == "Status":
                return col
            return None

        col_cfg = wait_settings_json(self.client_proc, _col_cfg, desc="ColumnSettings persisted to settings.json")
        cols = col_cfg.get("Columns") or {}
        for expected_col in ("Name", "Type", "Size", "Status", "Checkout", "LocalDate", "RemoteDate", "FullName"):
            self.assertIn(expected_col, cols, f"Missing column {expected_col} in ColumnSettings")
            col_meta = (cols[expected_col] or {}).get("Column") or {}
            self.assertGreater(col_meta.get("Width", 0), 0)
            self.assertGreaterEqual(col_meta.get("DisplayIndex", -1), 0)

    @tier(1)
    @feature("F9")
    def test_file_manager_tree_filter_and_refresh_async(self) -> None:
        self.bridge.call("file_manager.open_folder", {"path": "Projects/Parts", "timeout_ms": 30000}, timeout=35.0)

        # 1. Exercise ShowInactive entry filtering (obsolete.txt is logically deleted)
        self.bridge.vm_set(_FM_VM, "ShowInactive", False)
        active_count = wait_file_manager_idle(self.bridge, timeout=20.0)["entryCount"]
        active_names = {e["name"] for e in self.bridge.call("file_manager.state", {"rows": 50}).get("entries", [])}
        self.assertNotIn("obsolete.txt", active_names)

        def _wait_entry_count(pred, desc: str) -> dict:
            def _check() -> dict | None:
                st = self.bridge.call("file_manager.state", {"rows": 50})
                ready = st.get("IsListLoaded") and not st.get("IsEntriesLoading")
                return st if (ready and pred(st.get("entryCount", 0))) else None

            return wait_until(_check, timeout=15.0, desc=desc)

        self.bridge.vm_set(_FM_VM, "ShowInactive", True)
        st_inactive = _wait_entry_count(lambda n: n > active_count, "ShowInactive=True shows deleted entry")
        self.assertIn("obsolete.txt", {e["name"] for e in st_inactive.get("entries", [])})

        self.bridge.vm_set(_FM_VM, "ShowInactive", False)
        _wait_entry_count(lambda n: n == active_count, "ShowInactive=False restores active entry count")

        # 2. Exercise FolderFilterBox tree filtering & clear restore
        def _tree_summary() -> str:
            hits = self.bridge.call("ui.find", {"name": "TreeSummaryText"})
            return (hits[0].get("value") or "") if hits else ""

        summary_before = _tree_summary()
        self.assertTrue(summary_before, "TreeSummaryText element not found")
        self.assertNotIn("matching", summary_before.lower())

        self.bridge.call("ui.act", {"name": "FolderFilterBox", "action": "set_text", "value": "Assembly"})
        filtered_summary = wait_until(
            lambda: (lambda s: s if 'matching "Assembly"' in s else None)(_tree_summary()),
            timeout=10.0,
            desc="TreeSummaryText filtered to Assembly",
        )
        shown_n, total_n = [int(x.strip()) for x in filtered_summary.split("folders")[0].split("/")]
        self.assertGreater(shown_n, 0)
        self.assertLess(shown_n, total_n)

        for query, pred, desc in (
            ("zz_no_such_dir_999", lambda s: s.startswith("0 / "), "TreeSummaryText filtered to 0 matches"),
            ("", lambda s: bool(s) and "matching" not in s.lower(), "TreeSummaryText restored after clearing"),
        ):
            self.bridge.call("ui.act", {"name": "FolderFilterBox", "action": "set_text", "value": query})
            wait_until(lambda p=pred: p(_tree_summary()), timeout=10.0, desc=desc)

        # 3. Async file_manager.refresh responsiveness check
        def _refresh() -> dict:
            self.assertIs(self.bridge.call("file_manager.refresh").get("refreshing"), True)
            return wait_file_manager_idle(self.bridge, timeout=30.0)

        st, _ = run_responsive(self, self.bridge, _refresh, desc="file_manager.refresh")
        self.assertIs(st.get("IsTreeLoaded"), True)
        self.assertIs(st.get("IsListLoaded"), True)

    @tier(1)
    @feature("F9")
    def test_ui_screenshot_off_ui_thread_png_encoding(self) -> None:
        self.bridge.call("file_manager.open_folder", {"path": "Projects/Parts", "timeout_ms": 30000}, timeout=35.0)
        out_png = self.client_proc.isolated_home / "screenshots" / "fm_test.png"

        shot, _ = run_responsive(
            self,
            self.bridge,
            lambda: self.bridge.call("ui.screenshot", {"save_path": str(out_png), "include_data": True}, timeout=20.0),
            desc="ui.screenshot",
        )
        assert_png_screenshot(self, shot, out_png, check_mime=True, verify_b64_exact=True)

    @tier(2)
    @feature("F9")
    def test_file_manager_open_nonexistent_folder_or_file_returns_not_found(self) -> None:
        assert_commands_error(
            self,
            self.bridge,
            (
                ("file_manager.open_folder", {"path": "No/Such/Folder/Here"}),
                ("file_manager.open_folder", {"path": "Projects/Parts", "file_name": "no_such_file_999.txt"}),
            ),
            "not_found",
        )

    @tier(2)
    @feature("F9")
    def test_file_manager_select_entries_missing_reported(self) -> None:
        self.bridge.call("file_manager.open_folder", {"path": "Projects/Parts"})
        res = self.bridge.call("file_manager.select_entries", {"names": ["bracket.txt", "does_not_exist_123.txt"]})
        self.assertEqual([e.get("name") for e in res.get("selected", [])], ["bracket.txt"])
        self.assertEqual(res.get("missing"), ["does_not_exist_123.txt"])

    @tier(2)
    @feature("F9")
    def test_file_manager_empty_directory_state(self) -> None:
        opened = self.bridge.call("file_manager.open_folder", {"path": "Library"})
        self.assertIs(opened.get("loaded"), True)
        self.assertEqual(opened.get("entryCount"), 0)
        st = self.bridge.call("file_manager.state")
        self.assertIs(st.get("IsEmptyDirectory"), True)
        self.assertEqual(st.get("entryCount"), 0)

    @tier(2)
    @feature("F9")
    def test_file_manager_screenshot_invalid_window_id_returns_not_found(self) -> None:
        assert_command_error(self, lambda: self.bridge.call("ui.screenshot", {"window_id": 999999}), "not_found")

    @tier(2)
    @feature("F9")
    def test_file_manager_state_rows_limit_validation(self) -> None:
        self.bridge.call("file_manager.open_folder", {"path": "Projects/Parts"})
        st0 = self.bridge.call("file_manager.state", {"rows": 0})
        self.assertEqual(st0.get("entries"), [])
        self.assertGreaterEqual(st0.get("entryCount", 0), 1)
        self.assertEqual(len(self.bridge.call("file_manager.state", {"rows": 1}).get("entries") or []), 1)
