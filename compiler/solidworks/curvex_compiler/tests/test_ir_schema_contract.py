# Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
"""Gate: cad-planner/contracts/feature-graph.schema.json (curvex-1.0) <-> curvex_compiler/ir_schema.py.

Every covered_subset array and every per-node-type tool/required/enum entry in the JSON must equal
the Python registry, and the bundled example graph must validate. Drift on either side fails."""
import json
import os
import unittest

from curvex_compiler import ir_schema as s

_SCHEMA = os.path.normpath(os.path.join(os.path.dirname(__file__), "..", "..", "..", "..",
                                        "cad-planner", "contracts", "feature-graph.schema.json"))

_ARRAYS = {
    "node_types": s.NODE_TYPES, "datums": s.DATUMS, "expectations": s.EXPECTATIONS,
    "continuity_levels": frozenset(s.CONTINUITY_LEVELS), "sketch_entity_kinds": s.SKETCH_ENTITY_KINDS,
    "sketch3d_entity_kinds": s.SKETCH3D_ENTITY_KINDS, "plane_modes": s.PLANE_MODES,
    "curve_types": s.CURVE_TYPES, "surface_types": s.SURFACE_TYPES,
    "edit_face_operations": s.EDIT_FACE_OPERATIONS, "reference_as": s.REF_AS,
}


class SchemaContract(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        with open(_SCHEMA, encoding="utf-8") as fh:
            cls.doc = json.load(fh)

    def test_version(self):
        self.assertEqual(self.doc["_meta"]["version"], s.IR_VERSION)
        self.assertEqual(self.doc["properties"]["version"]["const"], s.IR_VERSION)

    def test_covered_subset_arrays(self):
        subset = self.doc["covered_subset"]
        for key, frozen in _ARRAYS.items():
            self.assertIn(key, subset, key)
            self.assertEqual(set(subset[key]), set(frozen), "drift in covered_subset.%s" % key)

    def test_node_type_table(self):
        table = self.doc["$defs"]["node_types"]
        self.assertEqual(set(table), set(s.NODE_SPECS))
        for t, (tool, required, enums) in s.NODE_SPECS.items():
            self.assertEqual(table[t]["tool"], tool, t)
            self.assertEqual(table[t]["required"], list(required), t)
            self.assertEqual({k: set(v) for k, v in table[t]["enums"].items()},
                             {k: set(v) for k, v in enums.items()}, t)

    def test_examples_validate(self):
        for ex in self.doc["examples"]:
            self.assertEqual(s.validate(ex), [])


if __name__ == "__main__":
    unittest.main()
