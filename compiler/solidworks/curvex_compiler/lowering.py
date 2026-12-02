# Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
"""Lowering: one validated curvex-1.0 IR node -> an ordered list of low-level tool calls (Op).

Pure functions — no I/O. References to earlier nodes ({"node": id, ...}) are left IN PLACE; the
compiler replaces them with runtime names at execute time (resolve_refs), because a feature's
runtime name (localized, renumbered — 'Yüzey-Süpürme1', 'Surface-Sweep2') is only known once the
node that creates it has run.
"""
from .ir_schema import NODE_SPECS

DATUM_PLANE = {"front": "Front Plane", "top": "Top Plane", "right": "Right Plane"}
# Node params that are never forwarded to the tool.
_META = frozenset(("id", "type", "note", "_comment"))
# Tool params whose value is a plain NAME string (a reference there resolves to the bare name,
# not to a selection spec object).
STRING_REF_KEYS = frozenset(("plane", "sketch", "ref_plane_name", "feature_name"))
# Per-tool exceptions: body_ops takes 'plane' as a selection-spec LIST (mirror plane), not a bare name.
_STRING_REF_KEYS_BY_TOOL = {"body_ops": frozenset(("sketch", "ref_plane_name", "feature_name"))}


def string_ref_keys(tool):
    return _STRING_REF_KEYS_BY_TOOL.get(tool, STRING_REF_KEYS)


class Op(object):
    __slots__ = ("tool", "params", "note")

    def __init__(self, tool, params, note=""):
        self.tool = tool
        self.params = params
        self.note = note

    def __repr__(self):
        return "Op(%r, %r)" % (self.tool, self.params)


def _forward(node, drop=()):
    return {k: v for k, v in node.items() if k not in _META and k not in drop}


def lower(node):
    ntype = node["type"]
    tool = NODE_SPECS[ntype][0]
    nid = node.get("id")

    if ntype == "plane":
        mode = node.get("mode", "offset")
        if mode == "offset":
            return [Op(tool, {"type": "plane", "ref_plane_name": DATUM_PLANE[node["datum"]],
                              "offset": float(node.get("offset", 0.0))}, "offset plane %s" % nid)]
        return [Op(tool, {"type": "plane_" + mode, "refs": node["refs"]}, "plane %s (%s)" % (nid, mode))]

    if ntype == "sketch":
        on = node["on"]
        ops = [Op(tool, {"plane": DATUM_PLANE[on] if isinstance(on, str) else on}, "sketch %s" % nid)]
        ops.extend(_entities(node))
        return ops

    if ntype == "sketch_3d":
        ops = [Op(tool, {"sketch_3d": True}, "3D sketch %s" % nid)]
        ops.extend(_entities(node))
        return ops

    if ntype == "curve":
        p = _forward(node, drop=("curve",))
        p["type"] = node["curve"]
        return [Op(tool, p, "curve %s (%s)" % (nid, node["curve"]))]

    if ntype == "surface":
        p = _forward(node, drop=("surface",))
        p["type"] = node["surface"]
        return [Op(tool, p, "surface %s (%s)" % (nid, node["surface"]))]

    if ntype == "solid_feature":
        p = _forward(node, drop=("feature",))
        p["type"] = node["feature"]
        return [Op(tool, p, "solid %s (%s)" % (nid, node["feature"]))]

    if ntype == "surface_to_solid":
        p = _forward(node)
        op = node["operation"]
        # the same argument mapping as the adapter's surface_to_solid tool
        if op in ("cut_with_surface", "thicken_fill") and "surface" not in p and "surfaces" in p:
            p["surface"] = p.pop("surfaces")
        if op == "knit_solid" and "surfaces" not in p and "surface" in p:
            p["surfaces"] = p.pop("surface")
        if op == "intersect" and "bodies" not in p and "surfaces" in p:
            p["bodies"] = p.pop("surfaces")
        return [Op(tool, p, "surface_to_solid %s (%s)" % (nid, op))]

    if ntype == "body_ops":
        p = _forward(node)
        pl = p.get("plane")
        if isinstance(pl, str) and pl in DATUM_PLANE:
            p["plane"] = [{"type": "plane", "name": DATUM_PLANE[pl]}]
        elif isinstance(pl, dict):
            p["plane"] = [pl]
        return [Op(tool, p, "body_ops %s (%s)" % (nid, node["operation"]))]

    if ntype == "rename":
        target = node.get("target")
        return [Op(tool, {"feature_name": target if target is not None else node["feature_name"],
                          "action": "rename", "new_name": node["new_name"]}, "rename %s -> %s" % (nid, node["new_name"]))]

    if ntype == "save":
        return [Op(tool, {"file_path": node["file_path"]}, "save %s" % nid)]

    if ntype == "export":
        return [Op(tool, {"file_path": node["file_path"], "format": node["format"]}, "export %s (%s)" % (nid, node["format"]))]

    if ntype == "verify":
        return [Op(tool, {"mode": "validate", "expect": node["expect"],
                          "include_diagnose": bool(node.get("include_diagnose", True))}, "verify %s" % nid)]

    if ntype == "continuity_check":
        return [Op(tool, {"mode": "continuity", "face_a": node["face_a"], "face_b": node["face_b"],
                          "up_to": node["require"],
                          **{k: node[k] for k in ("edge", "g0_tol_mm", "g1_tol_deg", "g2_tol_pct", "g3_tol_pct", "search_radius_mm")
                             if k in node}},
                   "continuity %s" % nid)]

    # every other node maps 1:1 onto its tool with the node params forwarded unchanged
    return [Op(tool, _forward(node), "%s %s" % (ntype, nid))]


def _entities(node):
    ops = []
    for j, e in enumerate(node.get("entities") or []):
        p = {k: v for k, v in e.items() if k != "kind"}
        p["entity_type"] = e["kind"]
        ops.append(Op("add_sketch_entity", p, "%s entity %d (%s)" % (node.get("id"), j, e["kind"])))
    return ops
