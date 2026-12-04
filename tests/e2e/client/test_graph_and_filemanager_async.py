"""E2E tests for Features F8 (Dependency Graph & N-01) and F9 (File Manager Async UI & Responsiveness)."""

from __future__ import annotations

import base64
import json
from pathlib import Path

from tests.e2e.client._helpers import (
    SharedClientTestCase,
    assert_command_error,
    create_isolated_server_folder,
    login_bridge,
    safe_permanent_delete,
    safe_unlink,
    seed_bulk_entries,
    seed_entry_with_version,
    unique_name,
    wait_file_manager_idle,
    wait_graph_idle,
    wait_until,
)
from tests.e2e.harness.reporting import feature, tier


class TestDependencyGraphF8(SharedClientTestCase):
    """Tier 1 & Tier 2 tests for F8 Dependency Graph View & N-01."""

    LOGIN_ROLE = "engineer"

    def setUp(self) -> None:
        super().setUp()
        self.ensure_logged_in("engineer")
        self.close_open_dialogs_best_effort()

    def _open_graph_with_root(self, entry_id: int, direction: str = "Children") -> None:
        self.bridge.call("nav.go", {"page": "DependencyGraph"})
        wait_until(
            lambda: any(
                v.get("key") == "DependencyGraphViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="DependencyGraphViewModel active",
        )
        self.bridge.call(
            "vm.set",
            {"vm": "DependencyGraphViewModel", "property": "Direction", "value": direction},
        )
        self.bridge.call(
            "vm.call",
            {"vm": "DependencyGraphViewModel", "method": "SetRoots", "args": [[entry_id], False]},
        )
        wait_graph_idle(self.bridge, timeout=20.0)

    @tier(1)
    @feature("F8")
    def test_graph_load_children_direction(self) -> None:
        frame_id = self.ctx.vault.sample_entries["frame.sldasm"]
        graph = self.bridge.call(
            "graph.load",
            {"entry_ids": [frame_id], "direction": "Children"},
        )
        self.assertEqual(graph.get("Roots"), [frame_id])
        node_names = {n.get("Name") for n in graph.get("Nodes", [])}
        self.assertEqual(
            node_names,
            {"frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt"},
        )
        edges = {(e.get("Parent"), e.get("Child")) for e in graph.get("Edges", [])}
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        bolt_id = self.ctx.vault.sample_entries["bolt.sldprt"]
        plate_id = self.ctx.vault.sample_entries["plate.sldprt"]
        self.assertTrue(
            {(frame_id, arm_id), (frame_id, bolt_id), (arm_id, bolt_id), (arm_id, plate_id)}.issubset(
                edges
            )
        )

    @tier(1)
    @feature("F8")
    def test_graph_load_parents_and_both_directions(self) -> None:
        bolt_id = self.ctx.vault.sample_entries["bolt.sldprt"]
        parents_graph = self.bridge.call(
            "graph.load",
            {"entry_ids": [bolt_id], "direction": "Parents"},
        )
        parent_names = {n.get("Name") for n in parents_graph.get("Nodes", [])}
        self.assertEqual(
            parent_names,
            {"bolt.sldprt", "arm.sldasm", "frame.sldasm", "frame.slddrw"},
        )

        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        both_graph = self.bridge.call(
            "graph.load",
            {"entry_ids": [arm_id], "direction": "Both"},
        )
        both_names = {n.get("Name") for n in both_graph.get("Nodes", [])}
        self.assertEqual(
            both_names,
            {"bolt.sldprt", "plate.sldprt", "arm.sldasm", "frame.sldasm", "frame.slddrw"},
        )

    @tier(1)
    @feature("F8")
    def test_dependency_graph_view_open_folder_select_and_details(self) -> None:
        self.bridge.call(
            "file_manager.open_folder",
            {"path": "Projects/Assembly", "file_name": "frame.sldasm"},
            timeout=30.0,
        )
        self.bridge.call(
            "file_manager.action",
            {"action": "ShowSelectedInGraph"},
            timeout=20.0,
        )
        wait_until(
            lambda: self.bridge.call("nav.current").get("page") == "DependencyGraphView",
            timeout=10.0,
            desc="Navigated to DependencyGraphView",
        )
        wait_graph_idle(self.bridge, timeout=20.0)
        wait_until(
            lambda: len(
                (self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "ShownGraph"}) or {}).get("Nodes") or []
            )
            >= 4,
            timeout=15.0,
            desc="ShownGraph populated for frame.sldasm",
        )

        shown = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "ShownGraph"})
        shown_names = {n.get("Name") for n in shown.get("Nodes", [])}
        self.assertIn("frame.sldasm", shown_names)
        self.assertIn("arm.sldasm", shown_names)

        frame_id = self.ctx.vault.sample_entries["frame.sldasm"]
        roots = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "Roots"})["items"]
        self.assertEqual(roots, [frame_id])
        status_text = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "StatusText"})
        self.assertNotIn("0 selected", status_text.lower())
        self.assertTrue(status_text.lower().startswith("1 selected"), f"Unexpected StatusText: {status_text!r}")

        # Verify entry list in DependencyGraphViewModel is populated
        entries = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "Entries"})
        self.assertGreaterEqual(entries.get("total", 0), 5)

        # Select frame.sldasm node details and verify DetailNode, DetailsText, IsDetailsOpen, ChildRows
        frame_node = next(n for n in shown["Nodes"] if n.get("Name") == "frame.sldasm")
        self.bridge.call(
            "vm.call",
            {
                "vm": "DependencyGraphViewModel",
                "method": "ShowDetailsAsync",
                "args": [frame_node, {"A": 255, "R": 59, "G": 130, "B": 246}],
            },
        )
        wait_until(
            lambda: self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "IsDetailsOpen"}) is True,
            timeout=10.0,
            desc="DependencyGraphViewModel IsDetailsOpen true for frame.sldasm",
        )
        self.bridge.call(
            "vm.call",
            {"vm": "DependencyGraphViewModel", "method": "SetSelectedDetailTab", "args": ["Dependents", True]},
        )
        wait_until(
            lambda: (self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "ChildRows"}) or {}).get("total", 0) >= 2,
            timeout=10.0,
            desc="DependencyGraphViewModel ChildRows populated for frame.sldasm",
        )
        detail_node = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "DetailNode"})
        details_text = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "DetailsText"})
        self.assertEqual((detail_node or {}).get("Name"), "frame.sldasm")
        self.assertIn("frame.sldasm", details_text)

    @tier(1)
    @feature("F8")
    def test_dependency_graph_atomic_theme_and_form_update_n01(self) -> None:
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        self._open_graph_with_root(arm_id, direction="Both")

        before_shown = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "ShownGraph"})
        before_count = len(before_shown.get("Nodes", []))
        self.assertEqual(before_count, 5)

        # Switch theme palette & form in Settings, then return to DependencyGraph (N-01)
        self.bridge.call("nav.go", {"page": "Settings"})
        wait_until(
            lambda: any(
                v.get("key") == "ThemeEditorViewModel" for v in self.bridge.call("vm.list")
            ),
            timeout=10.0,
            desc="ThemeEditorViewModel active",
        )
        palettes = self.bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "PaletteTitles"})["items"]
        forms = self.bridge.call("vm.get", {"vm": "ThemeEditorViewModel", "property": "FormTitles"})["items"]
        navy_idx = next(i for i, t in enumerate(palettes) if "navy" in t.lower())
        fancy_idx = next(i for i, t in enumerate(forms) if "fancy" in t.lower())

        self.bridge.call("vm.set", {"vm": "ThemeEditorViewModel", "property": "SelectedPaletteIndex", "value": navy_idx})
        self.bridge.call("vm.set", {"vm": "ThemeEditorViewModel", "property": "SelectedFormIndex", "value": fancy_idx})

        self.bridge.call("nav.go", {"page": "DependencyGraph"})
        self._open_graph_with_root(arm_id, direction="Both")
        after_shown = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "ShownGraph"})
        self.assertEqual(len(after_shown.get("Nodes", [])), 5)
        roots_after = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "Roots"})["items"]
        self.assertEqual(roots_after, [arm_id])
        status_text = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "StatusText"})
        self.assertNotIn("0 selected", status_text.lower())
        self.assertTrue(status_text.lower().startswith("1 selected"), f"Expected non-zero selection in StatusText: {status_text!r}")

        arm_node = next(n for n in after_shown["Nodes"] if n.get("Name") == "arm.sldasm")
        self.bridge.call(
            "vm.call",
            {
                "vm": "DependencyGraphViewModel",
                "method": "ShowDetailsAsync",
                "args": [arm_node, {"A": 255, "R": 59, "G": 130, "B": 246}],
            },
        )
        wait_until(
            lambda: self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "IsDetailsOpen"}) is True,
            timeout=10.0,
            desc="Detail panel open for arm.sldasm",
        )
        detail_node = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "DetailNode"})
        details_text = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "DetailsText"})
        self.assertEqual((detail_node or {}).get("Name"), "arm.sldasm")
        self.assertIn("arm.sldasm", details_text)

        shot_path = self.client_proc.isolated_home / "screenshots" / "graph_n01.png"
        shot = self.bridge.call(
            "ui.screenshot",
            {"save_path": str(shot_path), "include_data": True},
        )
        raw = shot_path.read_bytes()
        self.assertTrue(raw.startswith(b"\x89PNG\r\n\x1a\n"))
        self.assertEqual(shot["bytes"], len(raw))
        self.assertTrue((shot.get("base64") or "").startswith("iVBORw0KGgo"))
        self.assertGreater(shot["width"], 0)
        self.assertGreater(shot["height"], 0)

    @tier(1)
    @feature("F8")
    def test_dependency_graph_off_ui_thread_load_non_blocking(self) -> None:
        frame_id = self.ctx.vault.sample_entries["frame.sldasm"]

        def _workload() -> dict:
            self._open_graph_with_root(frame_id, direction="Children")
            self.bridge.call(
                "vm.set",
                {"vm": "DependencyGraphViewModel", "property": "Direction", "value": "Both"},
            )
            wait_graph_idle(self.bridge, timeout=20.0)
            return self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "ShownGraph"})

        shown, metrics = self.bridge.measure_ui_responsiveness(
            _workload,
            probe_interval_s=0.05,
            probe_method="nav.current",
            stall_threshold_ms=250.0,
        )
        self.assertGreaterEqual(len(shown.get("Nodes", [])), 5)
        self.assertEqual(metrics.error_count, 0)
        self.assertEqual(
            metrics.stalled_probes,
            0,
            f"UI thread stalled during DependencyGraph load: max={metrics.max_latency_ms:.1f}ms ({metrics})",
        )

    @tier(2)
    @feature("F8")
    def test_graph_load_leaf_and_nonexistent_entry(self) -> None:
        bolt_id = self.ctx.vault.sample_entries["bolt.sldprt"]
        leaf = self.bridge.call(
            "graph.load",
            {"entry_ids": [bolt_id], "direction": "Children"},
        )
        self.assertEqual([n["Id"] for n in leaf.get("Nodes", [])], [bolt_id])
        self.assertEqual(leaf.get("Edges"), [])

        missing = self.bridge.call(
            "graph.load",
            {"entry_ids": [9999999], "direction": "Children"},
            raise_on_failure=False,
        )
        if missing.get("ok"):
            self.assertEqual(missing["value"].get("Nodes"), [])
        else:
            self.assertIn((missing.get("error") or {}).get("code"), ("not_found", "server_error", "invalid_arguments"))

    @tier(2)
    @feature("F8")
    def test_graph_load_invalid_direction_and_empty_ids_rejected(self) -> None:
        assert_command_error(
            self,
            lambda: self.bridge.call("graph.load", {"entry_ids": [], "direction": "Children"}),
            "invalid_arguments",
        )
        frame_id = self.ctx.vault.sample_entries["frame.sldasm"]
        assert_command_error(
            self,
            lambda: self.bridge.call("graph.load", {"entry_ids": [frame_id], "direction": "Sideways"}),
            "invalid_arguments",
        )

    @tier(2)
    @feature("F8")
    def test_graph_show_paths_to_and_full_graph_reset(self) -> None:
        frame_id = self.ctx.vault.sample_entries["frame.sldasm"]
        plate_id = self.ctx.vault.sample_entries["plate.sldprt"]
        self._open_graph_with_root(frame_id, direction="Children")

        self.bridge.call(
            "vm.call",
            {"vm": "DependencyGraphViewModel", "method": "ShowPathsTo", "args": [[plate_id]]},
        )
        wait_until(
            lambda: self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "IsPathFocused"}) is True,
            timeout=10.0,
            desc="IsPathFocused true",
        )
        focused = self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "ShownGraph"})
        focused_names = {n.get("Name") for n in focused.get("Nodes", [])}
        self.assertIn("frame.sldasm", focused_names)
        self.assertIn("plate.sldprt", focused_names)

        self.bridge.call(
            "vm.invoke",
            {"vm": "DependencyGraphViewModel", "command": "ShowFullGraph", "wait": True},
        )
        wait_until(
            lambda: self.bridge.call("vm.get", {"vm": "DependencyGraphViewModel", "property": "IsPathFocused"}) is False,
            timeout=10.0,
            desc="IsPathFocused cleared",
        )

    @tier(2)
    @feature("F8")
    def test_graph_theme_switch_does_not_leak_handlers_on_leave(self) -> None:
        arm_id = self.ctx.vault.sample_entries["arm.sldasm"]
        self._open_graph_with_root(arm_id, direction="Children")

        for palette_idx in (1, 2, 3, 1):
            self.bridge.call("nav.go", {"page": "Settings"})
            wait_until(
                lambda: any(
                    v.get("key") == "ThemeEditorViewModel" for v in self.bridge.call("vm.list")
                ),
                timeout=10.0,
                desc="ThemeEditorViewModel active",
            )
            self.bridge.call(
                "vm.set",
                {"vm": "ThemeEditorViewModel", "property": "SelectedPaletteIndex", "value": palette_idx},
            )
            self.bridge.call("nav.go", {"page": "DependencyGraph"})

        self._open_graph_with_root(arm_id, direction="Both")
        tail = self.bridge.call("logs.tail", {"lines": 100})
        joined = "\n".join(tail.get("lines") or [])
        self.assertNotIn("ObjectDisposedException", joined)
        self.assertNotIn("Unhandled", joined)

    @tier(2)
    @feature("F8")
    def test_graph_deleted_entry_excluded_or_handled(self) -> None:
        del_id = self.ctx.vault.sample_entries["deleted"]
        res = self.bridge.call(
            "graph.load",
            {"entry_ids": [del_id], "direction": "Children"},
            raise_on_failure=False,
        )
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
        ctx = cls.ctx = SharedClientTestCase.ctx if hasattr(SharedClientTestCase, "ctx") else None
        if ctx is None:
            from tests.e2e.client._helpers import get_e2e_context
            ctx = get_e2e_context()
        cls.bulk_dir_id, cls.bulk_dir_name, cls.bulk_dir_path = create_isolated_server_folder(
            ctx.admin,
            ctx.vault.projects_dir_id,
            "f9_bulk_150",
        )
        cls.bulk_entry_ids = seed_bulk_entries(
            ctx.admin,
            cls.bulk_dir_id,
            ctx.vault.sample_types["txt"],
            count=150,
            prefix="bulk_part",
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

    def setUp(self) -> None:
        super().setUp()
        self.ensure_logged_in("engineer")
        self.close_open_dialogs_best_effort()

    @tier(1)
    @feature("F9")
    def test_file_manager_large_folder_async_load_non_blocking(self) -> None:
        opened, metrics = self.bridge.measure_ui_responsiveness(
            lambda: self.bridge.call(
                "file_manager.open_folder",
                {"path": self.bulk_dir_path, "timeout_ms": 60000},
                timeout=65.0,
            ),
            probe_interval_s=0.05,
            probe_method="nav.current",
            stall_threshold_ms=250.0,
        )
        self.assertIs(opened.get("loaded"), True)
        self.assertEqual(opened.get("entryCount"), 150)
        self.assertEqual(metrics.error_count, 0)
        self.assertEqual(
            metrics.stalled_probes,
            0,
            f"UI stalled opening 150-entry folder: max={metrics.max_latency_ms:.1f}ms ({metrics})",
        )

    @tier(1)
    @feature("F9")
    def test_file_manager_sort_entries_async_non_blocking(self) -> None:
        self.bridge.call(
            "file_manager.open_folder",
            {"path": self.bulk_dir_path, "timeout_ms": 60000},
            timeout=65.0,
        )

        def _sort_twice() -> tuple[dict, dict]:
            self.bridge.call(
                "vm.call",
                {"vm": "HackFileManagerViewModel", "method": "SortEntriesAsync", "args": ["Name", True]},
                timeout=20.0,
            )
            st_desc = self.bridge.call("file_manager.state", {"rows": 10})
            self.bridge.call(
                "vm.call",
                {"vm": "HackFileManagerViewModel", "method": "SortEntriesAsync", "args": ["Name", False]},
                timeout=20.0,
            )
            st_asc = self.bridge.call("file_manager.state", {"rows": 10})
            return st_desc, st_asc

        (st_desc, st_asc), metrics = self.bridge.measure_ui_responsiveness(
            _sort_twice,
            probe_interval_s=0.05,
            probe_method="nav.current",
            stall_threshold_ms=250.0,
        )
        desc_names = [e["name"] for e in st_desc["entries"]]
        asc_names = [e["name"] for e in st_asc["entries"]]
        self.assertEqual(desc_names, sorted(desc_names, reverse=True))
        self.assertEqual(asc_names, sorted(asc_names))
        self.assertEqual(st_asc["sort"], {"Field": "Name", "Descending": False})
        self.assertEqual(metrics.stalled_probes, 0, f"UI stalled during SortEntriesAsync: {metrics}")

    @tier(1)
    @feature("F9")
    def test_file_manager_grouped_and_flat_modes_with_batch_selection(self) -> None:
        self.bridge.call(
            "file_manager.open_folder",
            {"path": self.bulk_dir_path, "timeout_ms": 60000},
            timeout=65.0,
        )
        target_names = [f"bulk_part_{i:04d}.txt" for i in range(10)]

        def _group_and_select() -> tuple[dict, dict]:
            self.bridge.call(
                "vm.set",
                {"vm": "HackFileManagerViewModel", "property": "IsGroupingEnabled", "value": True},
            )
            self.bridge.call(
                "vm.invoke",
                {"vm": "HackFileManagerViewModel", "command": "GroupBy", "parameter": "Status", "wait": True},
            )
            sel1 = self.bridge.call("file_manager.select_entries", {"names": target_names})
            self.bridge.call(
                "vm.set",
                {"vm": "HackFileManagerViewModel", "property": "IsGroupingEnabled", "value": False},
            )
            st2 = self.bridge.call("file_manager.state", {"rows": 5})
            return sel1, st2

        (sel1, st2), metrics = self.bridge.measure_ui_responsiveness(
            _group_and_select,
            probe_interval_s=0.05,
            probe_method="nav.current",
            stall_threshold_ms=250.0,
        )
        self.assertEqual(len(sel1.get("selected", [])), 10)
        self.assertEqual(sel1.get("missing"), [])
        self.assertIs(st2.get("IsGroupingEnabled"), False)
        self.assertEqual(metrics.stalled_probes, 0, f"UI stalled during grouped batch select: {metrics}")

        # Verify File Manager column setup in flat mode (OdooEntryList + settings.json ColumnSettings)
        entry_tables = self.bridge.call("ui.find", {"name": "OdooEntryList"})
        self.assertTrue(entry_tables, "Expected OdooEntryList visible in flat mode")
        col_cfg = wait_until(
            lambda: (
                lambda raw: raw if raw.get("GroupingEnabled") is False and (raw.get("GroupBy") or {}).get("FieldName") == "Status" else None
            )((json.loads((self.client_proc.config_dir / "settings.json").read_text(encoding="utf-8")).get("UiConfig") or {}).get("ColumnSettings") or {})
            if (self.client_proc.config_dir / "settings.json").is_file()
            else None,
            timeout=5.0,
            desc="ColumnSettings persisted to settings.json",
        )
        cols = col_cfg.get("Columns") or {}
        for expected_col in ("Name", "Type", "Size", "Status", "Checkout", "LocalDate", "RemoteDate", "FullName"):
            self.assertIn(expected_col, cols, f"Missing column {expected_col} in ColumnSettings")
            col_meta = (cols[expected_col] or {}).get("Column") or {}
            self.assertGreater(col_meta.get("Width", 0), 0)
            self.assertGreaterEqual(col_meta.get("DisplayIndex", -1), 0)

    @tier(1)
    @feature("F9")
    def test_file_manager_tree_filter_and_refresh_async(self) -> None:
        self.bridge.call(
            "file_manager.open_folder",
            {"path": "Projects/Parts", "timeout_ms": 30000},
            timeout=35.0,
        )

        # 1. Exercise ShowInactive entry filtering (obsolete.txt is logically deleted)
        self.bridge.call("vm.set", {"vm": "HackFileManagerViewModel", "property": "ShowInactive", "value": False})
        st_active = wait_file_manager_idle(self.bridge, timeout=20.0)
        st_active_full = self.bridge.call("file_manager.state", {"rows": 50})
        active_names = {e["name"] for e in st_active_full.get("entries", [])}
        self.assertNotIn("obsolete.txt", active_names)
        active_count = st_active["entryCount"]

        self.bridge.call("vm.set", {"vm": "HackFileManagerViewModel", "property": "ShowInactive", "value": True})
        st_inactive = wait_until(
            lambda: (
                lambda s: s if s.get("IsListLoaded") and not s.get("IsEntriesLoading") and s.get("entryCount", 0) > active_count else None
            )(self.bridge.call("file_manager.state", {"rows": 50})),
            timeout=15.0,
            desc="ShowInactive=True shows deleted entry",
        )
        inactive_names = {e["name"] for e in st_inactive.get("entries", [])}
        self.assertIn("obsolete.txt", inactive_names)

        self.bridge.call("vm.set", {"vm": "HackFileManagerViewModel", "property": "ShowInactive", "value": False})
        wait_until(
            lambda: (
                lambda s: s if s.get("IsListLoaded") and not s.get("IsEntriesLoading") and s.get("entryCount") == active_count else None
            )(self.bridge.call("file_manager.state", {"rows": 50})),
            timeout=15.0,
            desc="ShowInactive=False restores active entry count",
        )

        # 2. Exercise FolderFilterBox tree filtering & clear restore
        summary_before = self.bridge.call("ui.find", {"name": "TreeSummaryText"})
        self.assertTrue(summary_before, "TreeSummaryText element not found")
        total_summary = summary_before[0].get("value") or ""
        self.assertNotIn("matching", total_summary.lower())

        self.bridge.call("ui.act", {"name": "FolderFilterBox", "action": "set_text", "value": "Assembly"})
        filtered_summary = wait_until(
            lambda: (
                lambda hits: hits[0].get("value")
                if hits and 'matching "Assembly"' in (hits[0].get("value") or "")
                else None
            )(self.bridge.call("ui.find", {"name": "TreeSummaryText"})),
            timeout=10.0,
            desc="TreeSummaryText filtered to Assembly",
        )
        shown_n, total_n = [int(x.strip()) for x in filtered_summary.split("folders")[0].split("/")]
        self.assertGreater(shown_n, 0)
        self.assertLess(shown_n, total_n)

        self.bridge.call("ui.act", {"name": "FolderFilterBox", "action": "set_text", "value": "zz_no_such_dir_999"})
        wait_until(
            lambda: (
                lambda hits: hits and (hits[0].get("value") or "").startswith("0 / ")
            )(self.bridge.call("ui.find", {"name": "TreeSummaryText"})),
            timeout=10.0,
            desc="TreeSummaryText filtered to 0 matches",
        )

        self.bridge.call("ui.act", {"name": "FolderFilterBox", "action": "set_text", "value": ""})
        wait_until(
            lambda: (
                lambda hits: hits and "matching" not in (hits[0].get("value") or "").lower()
            )(self.bridge.call("ui.find", {"name": "TreeSummaryText"})),
            timeout=10.0,
            desc="TreeSummaryText restored after clearing FolderFilterBox",
        )

        # 3. Async file_manager.refresh responsiveness check
        def _refresh() -> dict:
            ref = self.bridge.call("file_manager.refresh")
            self.assertIs(ref.get("refreshing"), True)
            return wait_file_manager_idle(self.bridge, timeout=30.0)

        st, metrics = self.bridge.measure_ui_responsiveness(
            _refresh,
            probe_interval_s=0.05,
            probe_method="nav.current",
            stall_threshold_ms=250.0,
        )
        self.assertIs(st.get("IsTreeLoaded"), True)
        self.assertIs(st.get("IsListLoaded"), True)
        self.assertEqual(metrics.stalled_probes, 0, f"UI stalled during file_manager.refresh: {metrics}")

    @tier(1)
    @feature("F9")
    def test_ui_screenshot_off_ui_thread_png_encoding(self) -> None:
        self.bridge.call(
            "file_manager.open_folder",
            {"path": "Projects/Parts", "timeout_ms": 30000},
            timeout=35.0,
        )
        out_png = self.client_proc.isolated_home / "screenshots" / "fm_test.png"

        shot, metrics = self.bridge.measure_ui_responsiveness(
            lambda: self.bridge.call(
                "ui.screenshot",
                {"save_path": str(out_png), "include_data": True},
                timeout=20.0,
            ),
            probe_interval_s=0.05,
            probe_method="nav.current",
            stall_threshold_ms=250.0,
        )
        self.assertEqual(shot.get("mimeType"), "image/png")
        self.assertGreater(shot.get("width", 0), 0)
        self.assertGreater(shot.get("height", 0), 0)
        self.assertTrue(out_png.is_file())
        raw = out_png.read_bytes()
        self.assertTrue(raw.startswith(b"\x89PNG\r\n\x1a\n"))
        self.assertEqual(shot.get("bytes"), len(raw))
        b64_val = shot.get("base64") or ""
        self.assertTrue(b64_val.startswith("iVBORw0KGgo"))
        if len(b64_val) <= 65536:
            self.assertEqual(base64.b64decode(b64_val), raw)
        self.assertEqual(metrics.stalled_probes, 0, f"UI stalled during ui.screenshot: {metrics}")

    @tier(2)
    @feature("F9")
    def test_file_manager_open_nonexistent_folder_or_file_returns_not_found(self) -> None:
        assert_command_error(
            self,
            lambda: self.bridge.call("file_manager.open_folder", {"path": "No/Such/Folder/Here"}),
            "not_found",
        )
        assert_command_error(
            self,
            lambda: self.bridge.call(
                "file_manager.open_folder",
                {"path": "Projects/Parts", "file_name": "no_such_file_999.txt"},
            ),
            "not_found",
        )

    @tier(2)
    @feature("F9")
    def test_file_manager_select_entries_missing_reported(self) -> None:
        self.bridge.call("file_manager.open_folder", {"path": "Projects/Parts"})
        res = self.bridge.call(
            "file_manager.select_entries",
            {"names": ["bracket.txt", "does_not_exist_123.txt"]},
        )
        selected_names = [e.get("name") for e in res.get("selected", [])]
        self.assertEqual(selected_names, ["bracket.txt"])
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
        assert_command_error(
            self,
            lambda: self.bridge.call("ui.screenshot", {"window_id": 999999}),
            "not_found",
        )

    @tier(2)
    @feature("F9")
    def test_file_manager_state_rows_limit_validation(self) -> None:
        self.bridge.call("file_manager.open_folder", {"path": "Projects/Parts"})
        st0 = self.bridge.call("file_manager.state", {"rows": 0})
        self.assertEqual(st0.get("entries"), [])
        self.assertGreaterEqual(st0.get("entryCount", 0), 1)
        st1 = self.bridge.call("file_manager.state", {"rows": 1})
        self.assertEqual(len(st1.get("entries") or []), 1)
