# Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
"""Structural validation of a Curvex surface Feature Graph (IR version curvex-1.0).

The vocabulary below is the machine-readable capability registry; the JSON schema at
cad-planner/contracts/feature-graph.schema.json mirrors it and test_ir_schema_contract.py diffs the
two. Validation is purely structural (types, required params, enums, reference order). It runs
BEFORE any execution call — a graph that fails here performs no CAD operation at all.

Graph:
    {"version": "curvex-1.0", "units": "m", "nodes": [ ... ], "expect": "open|closed|solid|any"}
Node:
    {"id": "n1", "type": "<node type>", ...type-specific params}
References to earlier nodes, anywhere inside a node's params:
    {"node": "<earlier id>"}                          -> that node's runtime feature/sketch name
    {"node": "<id>", "as": "sketch|feature|curve|surface|plane"}
    {"node": "<sketch id>", "segment": "Spline1"}     -> the sketch segment "Spline1@<sketch name>"
Units: lengths in METERS, angles in RADIANS (exactly what the low-level tools take).
"""

IR_VERSION = "curvex-1.0"
UNITS = frozenset(("m",))
DATUMS = frozenset(("front", "top", "right"))
EXPECTATIONS = frozenset(("any", "open", "closed", "solid"))
CONTINUITY_LEVELS = ("G0", "G1", "G2", "G3")

SKETCH_ENTITY_KINDS = frozenset(("line", "arc", "arc_center", "circle", "rectangle", "ellipse", "spline", "point"))
SKETCH3D_ENTITY_KINDS = frozenset(("spline_3d", "line_3d", "point"))
PLANE_MODES = frozenset(("offset", "normal_to_curve", "through_points"))
CURVE_TYPES = frozenset(("spline_3d", "equation_spline_3d", "xyz_points", "projected", "composite", "helix", "intersection"))
SURFACE_TYPES = frozenset(("planar", "extruded", "revolved", "offset", "ruled", "mid_surface"))
EDIT_FACE_OPERATIONS = frozenset(("delete", "delete_patch", "delete_fill", "replace", "move_offset", "move_translate", "intersect"))
REF_AS = frozenset(("sketch", "feature", "curve", "surface", "plane", "axis"))
# Hybrid (solid) vocabulary — added 29.11.2026 so a whole product (surfaces -> solid -> shell -> fillets
# -> save / STEP) can be built in ONE submit_feature_graph call instead of dozens of tool round trips.
SOLID_FEATURE_TYPES = frozenset(("extrude", "cut", "revolve", "revolve_cut", "sweep", "sweep_cut", "loft"))
SOLID_MODIFY_OPERATIONS = frozenset(("shell", "draft", "fillet", "chamfer"))
SURFACE_TO_SOLID_OPERATIONS = frozenset(("cut_with_surface", "knit_solid", "thicken_fill", "intersect"))
BODY_OPS_OPERATIONS = frozenset(("hide", "show", "delete", "keep", "combine", "split", "mirror", "move_copy"))
END_CONDITIONS = frozenset(("blind", "through_all", "through_all_both", "mid_plane", "up_to_next", "up_to_surface",
                            "offset_from_surface", "up_to_body", "up_to_vertex"))
EXPORT_FORMATS = frozenset(("STEP", "IGES", "STL"))
FINISHES = frozenset(("cast_aluminum", "machined_aluminum", "titanium", "satin_steel", "chrome", "polished_gold",
                      "copper", "brass", "heat_blued_steel", "matte_black", "gloss_black", "carbon", "red_anodized",
                      "blue_anodized", "ceramic_white", "cobalt_glaze", "rubber", "glass"))

# node type -> (low-level tool, required params, {param: allowed values})
NODE_SPECS = {
    "plane":            ("add_reference_geometry", (), {"mode": PLANE_MODES}),
    "sketch":           ("create_sketch", ("on", "entities"), {}),
    "sketch_3d":        ("create_sketch", ("entities",), {}),
    "curve":            ("create_curve", ("curve",), {"curve": CURVE_TYPES}),
    "surface":          ("create_surface", ("surface",), {"surface": SURFACE_TYPES}),
    "sweep_surface":    ("sweep_surface", ("path",), {}),
    "loft_surface":     ("loft_surface", ("profiles",), {}),
    "boundary_surface": ("boundary_surface", ("direction1",), {}),
    "fill_surface":     ("fill_surface", ("boundary",), {}),
    "trim_surface":     ("trim_surface", ("trim_tools", "pieces"), {"mode": frozenset(("standard", "mutual"))}),
    "extend_surface":   ("extend_surface", ("targets",), {}),
    "untrim_surface":   ("untrim_surface", ("targets",), {}),
    "knit_surface":     ("knit_surface", ("surfaces",), {}),
    "thicken_surface":  ("thicken_surface", ("surface",), {"direction": frozenset(("side1", "side2", "both"))}),
    "fillet_surface":   ("fillet_surface", ("radius",), {"mode": frozenset(("face", "edge"))}),
    "split_surface":    ("split_surface", ("faces",), {"mode": frozenset(("project", "intersect"))}),
    "edit_face":        ("edit_face", ("operation",), {"operation": EDIT_FACE_OPERATIONS}),
    "solid_feature":    ("solid_feature", ("feature",), {"feature": SOLID_FEATURE_TYPES, "end_condition": END_CONDITIONS}),
    "solid_modify":     ("solid_modify", ("operation",), {"operation": SOLID_MODIFY_OPERATIONS,
                                                           "profile": frozenset(("circular", "curvature_continuous"))}),
    "surface_to_solid": ("surface_to_solid", ("operation",), {"operation": SURFACE_TO_SOLID_OPERATIONS}),
    "body_ops":         ("body_ops", ("operation",), {"operation": BODY_OPS_OPERATIONS,
                                                       "mode": frozenset(("add", "subtract", "common"))}),
    "rename":           ("edit_feature", ("new_name",), {}),
    "save":             ("save_document", ("file_path",), {}),
    "export":           ("export_document", ("file_path", "format"), {"format": EXPORT_FORMATS}),
    "appearance":       ("set_appearance", ("targets",), {"finish": FINISHES}),
    "verify":           ("analyze_surface", ("expect",), {"expect": EXPECTATIONS}),
    "continuity_check": ("analyze_surface", ("face_a", "face_b", "require"), {"require": frozenset(CONTINUITY_LEVELS)}),
}
NODE_TYPES = frozenset(NODE_SPECS)
# Nodes that produce something a later node may reference by id.
REFERENCEABLE = NODE_TYPES - frozenset(("verify", "continuity_check", "rename", "save", "export", "appearance"))
# Numeric params that must be strictly positive when present.
POSITIVE_PARAMS = frozenset(("depth", "radius", "thickness", "circular_diameter", "height", "pitch", "revolutions"))


def is_ref(v):
    return isinstance(v, dict) and "node" in v and set(v) <= {"node", "as", "segment", "mark"}


def iter_refs(obj):
    """Yield every {"node": ...} reference nested anywhere in obj."""
    if is_ref(obj):
        yield obj
        return
    if isinstance(obj, dict):
        for v in obj.values():
            for r in iter_refs(v):
                yield r
    elif isinstance(obj, list):
        for v in obj:
            for r in iter_refs(v):
                yield r


def _in(v, allowed):
    """Membership test that never raises on unhashable values (a dict where a string belongs)."""
    return isinstance(v, (str, int, float, bool)) and v in allowed


def _num(v):
    return isinstance(v, (int, float)) and not isinstance(v, bool)


def validate(graph):
    """Return a list of human-readable errors (empty list == valid)."""
    errs = []
    if not isinstance(graph, dict):
        return ["graph must be a JSON object"]
    version = graph.get("version", IR_VERSION)
    if version != IR_VERSION:
        errs.append("version must be '%s' (got %r) — Curvex does not accept the solid-modeling "
                    "IR of the original SolidPilot" % (IR_VERSION, version))
    if not _in(graph.get("units", "m"), UNITS):
        errs.append("units must be 'm' (lengths in meters, angles in radians)")
    if "expect" in graph and not _in(graph["expect"], EXPECTATIONS):
        errs.append("expect must be one of %s" % sorted(EXPECTATIONS))
    nodes = graph.get("nodes")
    if not isinstance(nodes, list) or not nodes:
        errs.append("nodes must be a non-empty array")
        return errs

    seen = {}
    for i, node in enumerate(nodes):
        where = "nodes[%d]" % i
        if not isinstance(node, dict):
            errs.append("%s must be an object" % where)
            continue
        nid, ntype = node.get("id"), node.get("type")
        if not isinstance(nid, str) or not nid:
            errs.append("%s: id must be a non-empty string" % where)
        elif nid in seen:
            errs.append("%s: duplicate id '%s'" % (where, nid))
        where = "node '%s'" % nid if isinstance(nid, str) and nid else where
        if not _in(ntype, NODE_SPECS):
            errs.append("%s: unknown type %r (Curvex types: %s)" % (where, ntype, ", ".join(sorted(NODE_TYPES))))
            if isinstance(nid, str):
                seen[nid] = ntype
            continue
        _tool, required, enums = NODE_SPECS[ntype]
        for key in required:
            if key not in node or node[key] in (None, "", []):
                errs.append("%s (%s): missing required '%s'" % (where, ntype, key))
        for key, allowed in enums.items():
            if key in node and not _in(node[key], allowed):
                errs.append("%s (%s): %s must be one of %s (got %r)" % (where, ntype, key, sorted(allowed), node[key]))
        for key in POSITIVE_PARAMS:
            if key in node and (not _num(node[key]) or node[key] <= 0):
                errs.append("%s (%s): %s must be a positive number (meters)" % (where, ntype, key))
        errs.extend(_type_checks(where, ntype, node))
        for ref in iter_refs({k: v for k, v in node.items() if k not in ("id", "type")}):
            target = ref.get("node")
            if target not in seen:
                errs.append("%s: references '%s', which is not an EARLIER node (tree order is law)" % (where, target))
            elif seen[target] not in REFERENCEABLE:
                errs.append("%s: references '%s' (%s), which produces nothing referenceable" % (where, target, seen[target]))
            if "as" in ref and not _in(ref["as"], REF_AS):
                errs.append("%s: reference 'as' must be one of %s" % (where, sorted(REF_AS)))
            if "segment" in ref and seen.get(target) not in ("sketch", "sketch_3d", "curve"):
                errs.append("%s: 'segment' references need a sketch / sketch_3d / curve node" % where)
        if isinstance(nid, str) and nid:
            seen[nid] = ntype
    return errs


def _type_checks(where, ntype, node):
    errs = []
    if ntype == "plane":
        mode = node.get("mode", "offset")
        if mode == "offset":
            if not _in(node.get("datum"), DATUMS):
                errs.append("%s (plane): datum must be one of %s" % (where, sorted(DATUMS)))
            if "offset" in node and not _num(node["offset"]):
                errs.append("%s (plane): offset must be a number (meters)" % where)
        else:
            refs = node.get("refs")
            need = 2 if mode == "normal_to_curve" else 3
            if not isinstance(refs, list) or len(refs) != need:
                errs.append("%s (plane %s): refs must be an array of %d selection specs" % (where, mode, need))
    elif ntype in ("sketch", "sketch_3d"):
        kinds = SKETCH_ENTITY_KINDS if ntype == "sketch" else SKETCH3D_ENTITY_KINDS
        if ntype == "sketch":
            on = node.get("on")
            if not (is_ref(on) or _in(on, DATUMS)):
                errs.append("%s (sketch): 'on' must be a datum (%s) or {\"node\": <plane id>}" % (where, "/".join(sorted(DATUMS))))
        ents = node.get("entities")
        if isinstance(ents, list):
            for j, e in enumerate(ents):
                if not isinstance(e, dict) or not _in(e.get("kind"), kinds):
                    errs.append("%s (%s): entities[%d].kind must be one of %s" % (where, ntype, j, sorted(kinds)))
                    continue
                pts = e.get("points")
                if e["kind"] == "spline" and (not isinstance(pts, list) or len(pts) < 4 or len(pts) % 2):
                    errs.append("%s: entities[%d] spline needs points [x1,y1,x2,y2,...] (>= 2 points)" % (where, j))
                if e["kind"] == "spline_3d" and (not isinstance(pts, list) or len(pts) < 6 or len(pts) % 3):
                    errs.append("%s: entities[%d] spline_3d needs points [x1,y1,z1,...] (>= 2 points)" % (where, j))
        elif ents is not None:
            errs.append("%s (%s): entities must be an array" % (where, ntype))
    elif ntype == "curve":
        c = node.get("curve")
        pts = node.get("points")
        if c in ("spline_3d", "xyz_points") and (not isinstance(pts, list) or len(pts) < 6 or len(pts) % 3):
            errs.append("%s (curve %s): points must be [x1,y1,z1,...] (>= 2 points)" % (where, c))
        if c == "equation_spline_3d":
            for k in ("x_expression", "y_expression", "z_expression"):
                if not node.get(k):
                    errs.append("%s (curve equation_spline_3d): missing '%s'" % (where, k))
        if c in ("projected", "helix") and "sketch" not in node:
            errs.append("%s (curve %s): missing 'sketch'" % (where, c))
    elif ntype == "loft_surface":
        if isinstance(node.get("profiles"), list) and len(node["profiles"]) < 2:
            errs.append("%s (loft_surface): needs at least 2 profiles" % where)
    elif ntype == "sweep_surface":
        if not node.get("circular_profile") and "profile" not in node:
            errs.append("%s (sweep_surface): missing 'profile' (or set circular_profile with circular_diameter)" % where)
    elif ntype == "fillet_surface":
        mode = node.get("mode", "face")
        if mode == "face" and ("face_set1" not in node or "face_set2" not in node):
            errs.append("%s (fillet_surface face): needs face_set1 and face_set2" % where)
        if mode == "edge" and "edges" not in node:
            errs.append("%s (fillet_surface edge): needs edges" % where)
    elif ntype == "solid_feature":
        f = node.get("feature")
        if f in ("extrude", "cut", "revolve", "revolve_cut") and "sketch" not in node:
            errs.append("%s (solid_feature %s): missing 'sketch'" % (where, f))
        if f in ("extrude", "cut"):
            ec = node.get("end_condition", "blind")
            if ec in ("blind", "mid_plane") and f == "extrude" and not _num(node.get("depth")):
                errs.append("%s (solid_feature extrude %s): needs depth (meters)" % (where, ec))
            if ec in ("up_to_surface", "offset_from_surface", "up_to_body", "up_to_vertex") and "up_to" not in node:
                errs.append("%s (solid_feature %s %s): needs 'up_to'" % (where, f, ec))
        if f in ("sweep", "sweep_cut"):
            if "path" not in node:
                errs.append("%s (solid_feature %s): missing 'path'" % (where, f))
            if not node.get("circular_profile") and "profile" not in node:
                errs.append("%s (solid_feature %s): missing 'profile' (or circular_profile + circular_diameter)" % (where, f))
        if f == "loft" and (not isinstance(node.get("profiles"), list) or len(node["profiles"]) < 2):
            errs.append("%s (solid_feature loft): needs at least 2 profiles" % where)
    elif ntype == "solid_modify":
        op = node.get("operation")
        if op == "shell" and not _num(node.get("thickness")):
            errs.append("%s (solid_modify shell): needs thickness (meters)" % where)
        if op == "fillet":
            if not _num(node.get("radius")):
                errs.append("%s (solid_modify fillet): needs radius (meters)" % where)
            if "edges" not in node and "faces" not in node:
                errs.append("%s (solid_modify fillet): needs edges or faces" % where)
        if op == "draft":
            for k in ("neutral", "faces", "angle"):
                if k not in node:
                    errs.append("%s (solid_modify draft): missing '%s'" % (where, k))
        if op == "chamfer" and ("edges" not in node or not _num(node.get("distance"))):
            errs.append("%s (solid_modify chamfer): needs edges and distance" % where)
    elif ntype == "surface_to_solid":
        op = node.get("operation")
        if op in ("cut_with_surface", "thicken_fill") and "surface" not in node and "surfaces" not in node:
            errs.append("%s (surface_to_solid %s): missing 'surface'" % (where, op))
        if op in ("knit_solid", "intersect") and "surfaces" not in node and "bodies" not in node:
            errs.append("%s (surface_to_solid %s): missing 'surfaces'" % (where, op))
    elif ntype == "body_ops":
        op = node.get("operation")
        if op != "move_copy" and "bodies" not in node:
            errs.append("%s (body_ops %s): missing 'bodies'" % (where, op))
        if op == "mirror" and "plane" not in node:
            errs.append("%s (body_ops mirror): missing 'plane'" % where)
        if op == "split" and "tools" not in node:
            errs.append("%s (body_ops split): missing 'tools'" % where)
    elif ntype == "rename":
        t = node.get("target")
        if not (is_ref(t) or (isinstance(node.get("feature_name"), str) and node["feature_name"])):
            errs.append("%s (rename): give 'target': {\"node\": <id>} or 'feature_name'" % where)
        if not isinstance(node.get("new_name"), str) or not node["new_name"].strip():
            errs.append("%s (rename): new_name must be a non-empty string" % where)
    elif ntype == "appearance":
        t = node.get("targets")
        if not isinstance(t, list) or not t or not all(isinstance(x, dict) and x.get("type") in ("body", "face", "feature", "part") for x in t):
            errs.append("%s (appearance): targets must be a non-empty list of {type: body|face|feature|part, ...}" % where)
        if "finish" not in node and "color" not in node:
            errs.append("%s (appearance): give 'finish' and/or 'color' ('#RRGGBB')" % where)
    elif ntype in ("save", "export"):
        if not isinstance(node.get("file_path"), str) or not node["file_path"].strip():
            errs.append("%s (%s): file_path must be a full path string" % (where, ntype))
    elif ntype == "continuity_check":
        for k in ("face_a", "face_b"):
            if k in node and (not isinstance(node[k], int) or isinstance(node[k], bool) or node[k] < 0):
                errs.append("%s (continuity_check): %s must be a non-negative face index" % (where, k))
    return errs
