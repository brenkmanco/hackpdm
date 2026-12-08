"""hp.entry.dependency_graph: children, parents (latest versions only), and bidirectional traversal."""
from odoo.exceptions import UserError
from odoo.tests import tagged

from .common import HackpdmCase


@tagged("post_install", "-at_install")
class TestDependencyGraph(HackpdmCase):
    """    top.sldasm -> sub.sldasm -> bolt.sldprt, plate.sldprt
                      -> bolt.sldprt
           other.sldasm (latest) -> plate.sldprt
           old.sldasm: v1 used bolt, latest v2 uses nothing
    """

    @classmethod
    def _link(cls, parent_v, *child_vs):
        parent_v.write({"child_ids": [(6, 0, [v.id for v in child_vs])]})

    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.viewer = cls._create_viewer("hp_graph_viewer", "Viewer Graph")
        cls.folder = cls._make_dir("hp_graph_tests")
        cls.bolt, cls.bolt_v = cls._make_file("bolt.sldprt", b"b" * 100)
        cls.plate, cls.plate_v = cls._make_file("plate.sldprt", b"p" * 3000)
        cls.sub, cls.sub_v = cls._make_file("sub.sldasm", b"s" * 50)
        cls.top, cls.top_v = cls._make_file("top.sldasm", b"t" * 10)
        cls.other, cls.other_v = cls._make_file("other.sldasm", b"o")
        cls.old, cls.old_v1 = cls._make_file("old.sldasm", b"old 1")
        cls.lonely, _ = cls._make_file("lonely.txt", b"nothing")
        cls._link(cls.sub_v, cls.bolt_v, cls.plate_v)
        cls._link(cls.top_v, cls.sub_v, cls.bolt_v)
        cls._link(cls.other_v, cls.plate_v)
        cls._link(cls.old_v1, cls.bolt_v)
        cls._make_version(cls.old, b"old 2")

    def _graph(self, roots, direction, **kw):
        return self.env["hp.entry"].with_user(self.viewer).dependency_graph(roots, direction, **kw)

    @staticmethod
    def _edges(graph):
        return {tuple(edge) for edge in graph["edges"]}

    @staticmethod
    def _node_ids(graph):
        return {n["id"] for n in graph["nodes"]}

    def test_children(self):
        graph = self._graph(self.top.id, "children")
        self.assertEqual(graph["roots"], [self.top.id])
        self.assertEqual(self._node_ids(graph), {self.top.id, self.sub.id, self.bolt.id, self.plate.id})
        self.assertEqual(self._edges(graph), {
            (self.top.id, self.sub.id), (self.top.id, self.bolt.id),
            (self.sub.id, self.bolt.id), (self.sub.id, self.plate.id),
        })
        self.assertFalse(graph["truncated"])
        plate = next(n for n in graph["nodes"] if n["id"] == self.plate.id)
        self.assertEqual((plate["name"], plate["ext"], plate["size"]), ("plate.sldprt", "sldprt", 3000))
        self.assertEqual(plate["version_id"], self.plate_v.id)
        self.assertIn("plate.sldprt", plate["path"])
        self.assertEqual((plate["versions"], plate["checkout_user"]), (1, ""))
        self.assertIsInstance(plate["modified"], str)

    def test_parents_follow_only_latest_versions(self):
        graph = self._graph(self.bolt.id, "parents")
        self.assertEqual(self._node_ids(graph), {self.bolt.id, self.sub.id, self.top.id})
        self.assertEqual(self._edges(graph), {
            (self.sub.id, self.bolt.id), (self.top.id, self.bolt.id), (self.top.id, self.sub.id),
        })

    def test_both(self):
        graph = self._graph(self.sub.id, "both")
        self.assertEqual(self._node_ids(graph), {self.sub.id, self.top.id, self.bolt.id, self.plate.id})
        self.assertIn((self.top.id, self.sub.id), self._edges(graph))
        self.assertIn((self.sub.id, self.plate.id), self._edges(graph))

    def test_several_roots_and_a_file_without_dependencies(self):
        graph = self._graph([self.plate.id, self.lonely.id], "parents")
        self.assertEqual(sorted(graph["roots"]), sorted([self.plate.id, self.lonely.id]))
        self.assertEqual(
            self._node_ids(graph), {self.plate.id, self.lonely.id, self.sub.id, self.top.id, self.other.id}
        )

    def test_limits(self):
        graph = self._graph(self.top.id, "children", max_depth=1)
        self.assertEqual(self._node_ids(graph), {self.top.id, self.sub.id, self.bolt.id})
        self.assertTrue(graph["truncated"])
        graph = self._graph(self.top.id, "children", max_nodes=2)
        self.assertEqual(len(graph["nodes"]), 2)
        self.assertTrue(graph["truncated"])

    def test_missing_files_are_left_out(self):
        self.assertEqual(self._graph([999999999], "children")["nodes"], [])

    def test_bad_arguments(self):
        self._assert_raises_all(
            UserError,
            (("1", "children"), ([True], "children"), (self.top.id, "sideways"),
             (self.top.id, "children", -1), (self.top.id, "children", 5, 0)),
            lambda args: self.env["hp.entry"].with_user(self.viewer).dependency_graph(*args),
        )

    def test_both_discovers_parents_beyond_shared_nodes(self):
        """In R -> C -> P -> R plus X -> P, children-walk visits P, yet parents-walk must expand P to X."""
        folder = self._make_dir("hp_graph_cycle")
        names = ("R.sldasm", "C.sldasm", "P.sldasm", "X.sldasm")
        pairs = {n[0]: self._make_file(n, n.encode(), folder=folder) for n in names}
        for src, dst in (("R", "C"), ("C", "P"), ("P", "R"), ("X", "P")):
            self._link(pairs[src][1], pairs[dst][1])
        self.env.flush_all()

        graph = self._graph(pairs["R"][0].id, "both")
        self.assertEqual(self._node_ids(graph), {e.id for e, _ in pairs.values()})
        self.assertEqual(
            self._edges(graph),
            {(pairs[s][0].id, pairs[d][0].id) for s, d in (("R", "C"), ("C", "P"), ("P", "R"), ("X", "P"))},
        )
        self.assertFalse(graph["truncated"])

    def test_both_respects_max_nodes_without_starving_parents(self):
        """A wide children fanout must not starve parents when direction='both' and max_nodes is tight."""
        folder = self._make_dir("hp_graph_fanout")
        root_e, root_v = self._make_file("hub.sldasm", b"hub", folder=folder)
        children = [self._make_file(f"c{i}.sldprt", b"c", folder=folder) for i in range(4)]
        self._link(root_v, *[v for _, v in children])
        parents = [self._make_file(f"p{i}.sldasm", b"p", folder=folder) for i in range(2)]
        for _, pv in parents:
            self._link(pv, root_v)
        self.env.flush_all()

        graph = self._graph(root_e.id, "both", max_nodes=4)
        node_ids = self._node_ids(graph)
        self.assertEqual(len(node_ids), 4)
        self.assertTrue(graph["truncated"])
        self.assertTrue(any(e.id in node_ids for e, _ in children))
        self.assertTrue(any(e.id in node_ids for e, _ in parents))

    def test_both_respects_max_depth_per_direction(self):
        graph = self._graph(self.sub.id, "both", max_depth=1)
        self.assertEqual(self._node_ids(graph), {self.sub.id, self.top.id, self.bolt.id, self.plate.id})
        self.assertFalse(graph["truncated"])

        grand, grand_v = self._make_file("grand.sldasm", b"grand", folder=self.top.dir_id)
        self._link(grand_v, self.top_v)
        self.env.flush_all()

        graph2 = self._graph(self.sub.id, "both", max_depth=1)
        node_ids2 = self._node_ids(graph2)
        self.assertIn(self.top.id, node_ids2)
        self.assertNotIn(grand.id, node_ids2)
        self.assertTrue(graph2["truncated"])
