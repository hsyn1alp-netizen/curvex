# Curvex (c) 2026, derived from SolidPilot (c) Çağatay Bakan — AGPL-3.0-only.
# Curvex — curvex_compiler unit tests (offline: a fake ExecutionPort stands in for the REST layer).
import unittest

from curvex_compiler import compile_and_run, validate
from curvex_compiler.execution_port import ExecutionPort
from curvex_compiler.lowering import lower


class FakePort(ExecutionPort):
    """Simulates the execution layer: bumps state_version on writes, names features like SolidWorks."""

    def __init__(self, fail_tool=None, verified=True, achieved="G2"):
        self.sv = 10
        self.calls = []
        self.fail_tool = fail_tool
        self.verified = verified
        self.achieved = achieved
        self.counter = {}

    def get_state(self):
        return self.sv

    def execute(self, tool, params, state_version):
        self.calls.append((tool, params, state_version))
        if state_version != self.sv:
            return {"status": "FAILED", "error": {"code": "INVALID_STATE_VERSION", "message": "sv"}}
        if tool == self.fail_tool:
            return {"status": "FAILED", "error": {"code": "FEATURE_NOT_CREATED", "message": "boom"}}
        if tool == "analyze_surface":
            if params["mode"] == "validate":
                return {"status": "COMPLETED", "stateVersion": self.sv, "cadState": {},
                        "result_geometry": {"verified": self.verified, "bodies": [{"classification": "Valid open"}],
                                            "feature_health": {"errors": 0}, "body_count": {"sheet_bodies": 1}}}
            return {"status": "COMPLETED", "stateVersion": self.sv, "cadState": {},
                    "result_geometry": {"achieved": self.achieved}}
        self.sv += 1
        n = self.counter[tool] = self.counter.get(tool, 0) + 1
        cad = {"features": []}
        geo = None
        if tool == "create_sketch":
            cad["activeSketch"] = ("3DSketch%d" if params.get("sketch_3d") else "Sketch%d") % n
        elif tool == "add_reference_geometry":
            cad["features"] = ["Plane%d" % n]
        elif tool != "add_sketch_entity":
            geo = {"feature": "%s%d" % (tool, n)}
            if tool == "create_curve" and params.get("type") == "spline_3d":
                geo["details"] = {"sketch": "3DSketch%d" % (90 + n)}
        r = {"status": "COMPLETED", "stateVersion": self.sv, "cadState": cad}
        if geo:
            r["result_geometry"] = geo
        return r


LOFT = {
    "version": "curvex-1.0", "units": "m",
    "nodes": [
        {"id": "p1", "type": "sketch", "on": "front", "entities": [{"kind": "spline", "points": [-0.05, 0, 0, 0.02, 0.05, 0]}]},
        {"id": "pl", "type": "plane", "datum": "front", "offset": 0.08},
        {"id": "p2", "type": "sketch", "on": {"node": "pl"}, "entities": [{"kind": "spline", "points": [-0.05, 0.01, 0, 0.03, 0.05, 0.01]}]},
        {"id": "s1", "type": "loft_surface", "profiles": [{"node": "p1"}, {"node": "p2"}]},
        {"id": "v1", "type": "verify", "expect": "open"},
    ],
}


class Validation(unittest.TestCase):
    def test_valid_loft(self):
        self.assertEqual(validate(LOFT), [])

    def test_rejects_original_solid_vocabulary(self):
        errs = validate({"nodes": [{"id": "a", "type": "extrude", "depth": 0.01}]})
        self.assertTrue(any("unknown type 'extrude'" in e for e in errs), errs)

    def test_rejects_wrong_version(self):
        errs = validate({"version": "0.7.2-draft", "nodes": [{"id": "a", "type": "verify", "expect": "any"}]})
        self.assertTrue(any("version" in e for e in errs))

    def test_forward_reference_rejected(self):
        g = {"nodes": [{"id": "s", "type": "loft_surface", "profiles": [{"node": "a"}, {"node": "b"}]},
                       {"id": "a", "type": "sketch_3d", "entities": [{"kind": "spline_3d", "points": [0, 0, 0, 1, 1, 1]}]}]}
        errs = validate(g)
        self.assertTrue(any("not an EARLIER node" in e for e in errs), errs)

    def test_reference_to_verify_rejected(self):
        g = {"nodes": [{"id": "v", "type": "verify", "expect": "any"},
                       {"id": "k", "type": "knit_surface", "surfaces": [{"node": "v"}]}]}
        self.assertTrue(any("produces nothing referenceable" in e for e in validate(g)))

    def test_required_and_enums(self):
        errs = validate({"nodes": [
            {"id": "a", "type": "surface", "surface": "magic"},
            {"id": "b", "type": "thicken_surface", "surface": [{"type": "body", "index": 0}], "direction": "up", "thickness": -1},
            {"id": "c", "type": "loft_surface", "profiles": [{"type": "sketch", "name": "S1"}]},
            {"id": "d", "type": "continuity_check", "face_a": 0, "face_b": 1, "require": "G9"},
        ]})
        joined = " | ".join(errs)
        for frag in ("surface must be one of", "direction must be one of", "thickness must be a positive",
                     "at least 2 profiles", "require must be one of"):
            self.assertIn(frag, joined)

    def test_spline_point_shapes(self):
        errs = validate({"nodes": [{"id": "a", "type": "sketch_3d", "entities": [{"kind": "spline_3d", "points": [0, 0, 0, 1]}]},
                                   {"id": "b", "type": "curve", "curve": "xyz_points", "points": [0, 0]}]})
        self.assertEqual(len(errs), 2, errs)


class Lowering(unittest.TestCase):
    def test_sketch_lowering(self):
        ops = lower(LOFT["nodes"][0])
        self.assertEqual([o.tool for o in ops], ["create_sketch", "add_sketch_entity"])
        self.assertEqual(ops[0].params, {"plane": "Front Plane"})
        self.assertEqual(ops[1].params["entity_type"], "spline")

    def test_surface_and_curve_discriminators(self):
        op = lower({"id": "x", "type": "surface", "surface": "revolved", "sketch": "S", "angle": 3.14})[0]
        self.assertEqual((op.tool, op.params["type"], op.params["angle"]), ("create_surface", "revolved", 3.14))
        self.assertNotIn("surface", op.params)
        op = lower({"id": "c", "type": "curve", "curve": "helix", "sketch": "S", "height": 0.1, "pitch": 0.01})[0]
        self.assertEqual((op.tool, op.params["type"]), ("create_curve", "helix"))

    def test_verify_is_read_only_analyze(self):
        op = lower({"id": "v", "type": "verify", "expect": "solid"})[0]
        self.assertEqual((op.tool, op.params["mode"], op.params["expect"]), ("analyze_surface", "validate", "solid"))


class Run(unittest.TestCase):
    def test_loft_run_threads_state_and_resolves_names(self):
        port = FakePort()
        res = compile_and_run(port, LOFT)
        self.assertEqual(res.status, "COMPLETED", res.to_dict())
        tools = [c[0] for c in port.calls]
        self.assertEqual(tools, ["create_sketch", "add_sketch_entity", "add_reference_geometry", "create_sketch",
                                 "add_sketch_entity", "loft_surface", "analyze_surface"])
        # sketch on plane node -> runtime plane NAME string
        self.assertEqual(port.calls[3][1]["plane"], "Plane1")
        # loft profiles -> sketch selection specs with runtime names
        self.assertEqual(port.calls[5][1]["profiles"], [{"type": "sketch", "name": "Sketch1"}, {"type": "sketch", "name": "Sketch2"}])
        # every write saw the current state_version
        self.assertEqual([c[2] for c in port.calls], [10, 11, 12, 13, 14, 15, 16])
        self.assertIn("verified=True", res.summary())

    def test_failure_stops_and_reports(self):
        port = FakePort(fail_tool="loft_surface")
        res = compile_and_run(port, LOFT)
        self.assertEqual(res.status, "FAILED")
        self.assertEqual(res.error["node_id"], "s1")
        self.assertEqual(res.error["code"], "FEATURE_NOT_CREATED")
        self.assertEqual(res.nodes_completed, 3)
        self.assertNotIn("analyze_surface", [c[0] for c in port.calls])
        self.assertIn("not transactional", res.summary())

    def test_verify_failure_fails_build(self):
        res = compile_and_run(FakePort(verified=False), LOFT)
        self.assertEqual(res.status, "FAILED")
        self.assertEqual(res.error["code"], "VERIFY_FAILED")

    def test_graph_expect_appends_verify(self):
        g = dict(LOFT, nodes=LOFT["nodes"][:-1], expect="open")
        port = FakePort()
        res = compile_and_run(port, g)
        self.assertEqual(res.status, "COMPLETED")
        self.assertEqual(port.calls[-1][1], {"mode": "validate", "expect": "open", "include_diagnose": True})
        self.assertEqual(res.nodes_total, 5)

    def test_continuity_gate(self):
        g = {"nodes": [{"id": "c", "type": "continuity_check", "face_a": 0, "face_b": 1, "require": "G2"}]}
        self.assertEqual(compile_and_run(FakePort(achieved="G2"), g).status, "COMPLETED")
        bad = compile_and_run(FakePort(achieved="G1"), g)
        self.assertEqual((bad.status, bad.error["code"]), ("FAILED", "CONTINUITY_FAILED"))

    def test_segment_reference_and_curve_name(self):
        g = {"nodes": [
            {"id": "path", "type": "curve", "curve": "spline_3d", "points": [0, 0, 0, 0.05, 0.02, 0.1, 0.1, 0, 0.2]},
            {"id": "prof", "type": "sketch", "on": "top", "entities": [{"kind": "circle", "cx": 0, "cy": 0, "radius": 0.005}]},
            {"id": "sw", "type": "sweep_surface", "profile": {"node": "prof"}, "path": {"node": "path", "segment": "Spline1"}},
        ]}
        port = FakePort()
        res = compile_and_run(port, g)
        self.assertEqual(res.status, "COMPLETED", res.to_dict())
        sweep = [c for c in port.calls if c[0] == "sweep_surface"][0][1]
        self.assertEqual(sweep["path"], [{"type": "sketch_segment", "name": "Spline1@3DSketch91"}])
        self.assertEqual(sweep["profile"], [{"type": "sketch", "name": "Sketch1"}])

    def test_validation_failure_executes_nothing(self):
        port = FakePort()
        res = compile_and_run(port, {"nodes": [{"id": "a", "type": "box"}]})
        self.assertEqual(res.status, "FAILED")
        self.assertEqual(port.calls, [])


if __name__ == "__main__":
    unittest.main()


class HybridNodeTests(unittest.TestCase):
    """Hybrid vocabulary (29.11.2026): solid / body / rename / save / export nodes."""

    def _graph(self, nodes, expect="any"):
        return {"version": "curvex-1.0", "units": "m", "expect": expect, "nodes": nodes}

    def test_validate_hybrid_ok(self):
        from curvex_compiler.ir_schema import validate
        g = self._graph([
            {"id": "s", "type": "sketch", "on": "top", "entities": [{"kind": "circle", "cx": 0, "cy": 0, "radius": 0.02}]},
            {"id": "b", "type": "solid_feature", "feature": "extrude", "sketch": {"node": "s"}, "depth": 0.01},
            {"id": "sh", "type": "solid_modify", "operation": "shell", "thickness": 0.001, "faces": [{"type": "face", "index": 0}]},
            {"id": "f", "type": "solid_modify", "operation": "fillet", "radius": 0.002, "edges": [{"type": "edge", "index": 1}],
             "profile": "curvature_continuous"},
            {"id": "m", "type": "body_ops", "operation": "mirror", "bodies": [{"type": "body", "index": 0}], "plane": "right"},
            {"id": "r", "type": "rename", "target": {"node": "b"}, "new_name": "Final_Solid"},
            {"id": "sv", "type": "save", "file_path": "C:\\\\x\\\\a.SLDPRT"},
            {"id": "ex", "type": "export", "format": "STEP", "file_path": "C:\\\\x\\\\a.step"},
        ])
        self.assertEqual(validate(g), [])

    def test_validate_hybrid_errors(self):
        from curvex_compiler.ir_schema import validate
        g = self._graph([
            {"id": "b", "type": "solid_feature", "feature": "extrude"},
            {"id": "sh", "type": "solid_modify", "operation": "shell"},
            {"id": "e", "type": "export", "format": "OBJ", "file_path": "x"},
            {"id": "r", "type": "rename", "new_name": ""},
        ])
        errs = " ".join(validate(g))
        for frag in ("missing 'sketch'", "needs thickness", "format", "rename"):
            self.assertIn(frag, errs)

    def test_lowering_maps(self):
        from curvex_compiler.lowering import lower
        op = lower({"id": "b", "type": "solid_feature", "feature": "cut", "sketch": {"node": "s"}, "end_condition": "through_all"})[0]
        self.assertEqual((op.tool, op.params["type"]), ("solid_feature", "cut"))
        self.assertNotIn("feature", op.params)
        op = lower({"id": "i", "type": "surface_to_solid", "operation": "intersect", "surfaces": [{"type": "body", "index": 0}]})[0]
        self.assertIn("bodies", op.params)
        op = lower({"id": "m", "type": "body_ops", "operation": "mirror", "bodies": [], "plane": "front"})[0]
        self.assertEqual(op.params["plane"], [{"type": "plane", "name": "Front Plane"}])
        op = lower({"id": "r", "type": "rename", "target": {"node": "b"}, "new_name": "X"})[0]
        self.assertEqual((op.tool, op.params["action"]), ("edit_feature", "rename"))

    def test_rename_updates_later_references(self):
        from curvex_compiler.compiler import compile_and_run
        calls = []

        class Port(object):
            def get_state(self):
                return 1

            def execute(self, tool, params, sv):
                calls.append((tool, params))
                feat = {"solid_feature": "Boss-Extrude1"}.get(tool)
                cad = {"activeSketch": "Sketch1"} if tool == "create_sketch" else {}
                geo = {"feature": feat} if feat else {}
                return {"status": "COMPLETED", "stateVersion": sv + 1, "cadState": cad, "result_geometry": geo}

        g = self._graph([
            {"id": "s", "type": "sketch", "on": "top", "entities": [{"kind": "circle", "cx": 0, "cy": 0, "radius": 0.02}]},
            {"id": "b", "type": "solid_feature", "feature": "extrude", "sketch": {"node": "s"}, "depth": 0.01},
            {"id": "r", "type": "rename", "target": {"node": "b"}, "new_name": "Final_Solid"},
            {"id": "m", "type": "body_ops", "operation": "mirror", "bodies": [{"node": "b"}], "plane": "right"},
        ])
        res = compile_and_run(Port(), g)
        self.assertEqual(res.status, "COMPLETED", res.error)
        rename = [p for t, p in calls if t == "edit_feature"][0]
        self.assertEqual(rename["feature_name"], "Boss-Extrude1")
        mirror = [p for t, p in calls if t == "body_ops"][0]
        self.assertEqual(mirror["bodies"][0]["name"], "Final_Solid")
        self.assertEqual(mirror["plane"], [{"type": "plane", "name": "Right Plane"}])
