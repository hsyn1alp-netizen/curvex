# Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
"""Compiler orchestrator: validate -> (per node) lower -> resolve references -> execute, threading
state_version through the run (same model as SolidPilot's pycompiler).

Failure model (CAD ops are NOT transactional): nodes run in declaration order; on the first failure
the run STOPS, no rollback is attempted, and the result reports how far it got plus a feature-level
error. Verification nodes (verify / continuity_check) are READ-ONLY analyze_surface calls whose
result must meet the node's requirement — a build that "ran" but produced the wrong topology fails.

Public API:
    compile_and_run(port, graph) -> CompileResult
"""
from . import lowering
from .errors import FeatureError
from .ir_schema import CONTINUITY_LEVELS, is_ref, validate


class CompileResult(object):
    """Outcome of one compile+run. Plain data so the adapter can render it however it likes."""

    def __init__(self):
        self.status = "COMPLETED"          # COMPLETED | FAILED
        self.nodes_total = 0
        self.nodes_completed = 0
        self.exec_calls = 0
        self.node_log = []                 # [{id, type, status, feature, ops:[{tool, note, state_version}]}]
        self.verifications = []            # results of verify / continuity_check nodes
        self.final_state_version = None
        self.error = None                  # {code, message, [node_id, node_type, step]}

    def to_dict(self):
        return {
            "status": self.status,
            "nodes_total": self.nodes_total,
            "nodes_completed": self.nodes_completed,
            "exec_calls": self.exec_calls,
            "final_state_version": self.final_state_version,
            "error": self.error,
            "verifications": self.verifications,
            "node_log": self.node_log,
        }

    def summary(self):
        if self.status == "COMPLETED":
            feats = ", ".join("%s=%s" % (n["id"], n.get("feature")) for n in self.node_log if n.get("feature"))
            ver = "; ".join(v["summary"] for v in self.verifications)
            return ("COMPLETED | IR built %d/%d nodes | exec_calls=%d%s%s"
                    % (self.nodes_completed, self.nodes_total, self.exec_calls,
                       (" | features: " + feats) if feats else "",
                       (" | verification: " + ver) if ver else " | verification: none requested"))
        err = self.error or {}
        if err.get("code") == "VALIDATION_FAILED":
            return "FAILED | VALIDATION_FAILED | %s | no execution performed" % err.get("message")
        step = err.get("step")
        return ("FAILED | %s | node %s (%s)%s: %s | completed %d/%d nodes before failure "
                "(partial geometry may remain — CAD ops are not transactional)"
                % (err.get("code"), err.get("node_id"), err.get("node_type"),
                   (" step=%s" % step) if step else "", err.get("message"),
                   self.nodes_completed, self.nodes_total))


def compile_and_run(port, graph):
    result = CompileResult()
    errors = validate(graph)
    if errors:
        result.status = "FAILED"
        result.error = {"code": "VALIDATION_FAILED", "message": "; ".join(errors)}
        return result

    nodes = list(graph["nodes"])
    if graph.get("expect") and graph["expect"] != "any":
        nodes.append({"id": "_expect", "type": "verify", "expect": graph["expect"]})
    result.nodes_total = len(nodes)

    try:
        sv = port.get_state()
    except Exception as ex:
        result.status = "FAILED"
        result.error = {"code": "STATE_SEED_FAILED", "message": str(ex)}
        return result

    node_names = {}     # node id -> runtime feature / sketch name
    node_types = {n.get("id"): n.get("type") for n in nodes}
    for node in nodes:
        nid, ntype = node.get("id"), node.get("type")
        rec = {"id": nid, "type": ntype, "status": "PENDING", "feature": None, "ops": []}
        try:
            for op in lowering.lower(node):
                params = resolve_refs(op.params, node_names, node_types, nid, ntype, op.tool)
                resp = port.execute(op.tool, params, sv)
                result.exec_calls += 1
                sv = _advance(resp, sv, nid, ntype, op)
                name = _created_name(op, resp)
                if ntype == "rename":
                    # later nodes that reference the renamed node must use its NEW name
                    tgt = node.get("target")
                    if is_ref(tgt) and tgt["node"] in node_names:
                        node_names[tgt["node"]] = node["new_name"]
                    name = None
                elif ntype in ("save", "export", "appearance"):
                    name = None
                if name:
                    node_names[nid] = name
                    rec["feature"] = name
                if ntype in ("verify", "continuity_check"):
                    result.verifications.append(_check_verification(node, resp))
                rec["ops"].append({"tool": op.tool, "note": op.note, "state_version": sv})
            rec["status"] = "COMPLETED"
            result.node_log.append(rec)
            result.nodes_completed += 1
        except FeatureError as fe:
            rec["status"] = "FAILED"
            result.node_log.append(rec)
            result.status = "FAILED"
            result.error = {"code": fe.code, "message": fe.message, "node_id": fe.node_id or nid,
                            "node_type": ntype, "step": fe.step}
            result.final_state_version = sv
            return result
        except Exception as ex:  # never let a bug crash the host; report it as a clean failure
            rec["status"] = "FAILED"
            result.node_log.append(rec)
            result.status = "FAILED"
            result.error = {"code": "NODE_UNEXPECTED", "message": "%s: %s" % (type(ex).__name__, ex),
                            "node_id": nid, "node_type": ntype}
            result.final_state_version = sv
            return result

    result.final_state_version = sv
    return result


def _created_name(op, resp):
    """The runtime name a node's op created: a sketch's name lives in cadState.activeSketch; a
    surface/curve tool reports its main feature in result_geometry.feature; the original
    tools report it in cadState.features[0]."""
    cad = resp.get("cadState") or {}
    if op.tool == "create_sketch":
        return cad.get("activeSketch")
    if op.tool in ("add_sketch_entity", "analyze_surface"):
        return None
    geo = resp.get("result_geometry") or {}
    if isinstance(geo, dict):
        det = geo.get("details") or {}
        if op.tool == "create_curve" and isinstance(det, dict) and det.get("sketch"):
            return det["sketch"]
        if geo.get("feature"):
            return geo["feature"]
    feats = cad.get("features") or []
    return feats[-1] if feats else None


def resolve_refs(params, names, types, nid, ntype, tool):
    """Replace every {"node": id, ...} reference with its runtime selection spec / name."""
    def spec_for(ref, as_string):
        target = ref["node"]
        name = names.get(target)
        if not name:
            raise FeatureError("node '%s' was referenced but recorded no runtime name" % target,
                               code="NODE_FEATURE_UNAVAILABLE", node_id=nid, node_type=ntype, step=tool)
        if "segment" in ref:
            out = {"type": "sketch_segment", "name": "%s@%s" % (ref["segment"], name)}
        else:
            if as_string:
                return name
            kind = ref.get("as") or ("sketch" if types.get(target) in ("sketch", "sketch_3d") else
                                     "plane" if types.get(target) == "plane" else "feature")
            out = {"type": kind, "name": name}
        if "mark" in ref:
            out["mark"] = ref["mark"]
        return out

    skeys = lowering.string_ref_keys(tool)

    def walk(v, key=None):
        if is_ref(v):
            return spec_for(v, key in skeys)
        if isinstance(v, dict):
            return {k: walk(x, k) for k, x in v.items()}
        if isinstance(v, list):
            return [walk(x, key if key in skeys else None) for x in v]
        return v

    out = walk(params)
    # a 'sketch' param is a single name for the tools; profile/path-style params are spec lists
    for k, v in list(out.items()):
        if k not in skeys and isinstance(v, dict) and "type" in v and "name" in v:
            out[k] = [v]
    return out


def _check_verification(node, resp):
    geo = resp.get("result_geometry") or {}
    nid = node.get("id")
    if node["type"] == "verify":
        ok = bool(geo.get("verified"))
        summary = "%s expect=%s verified=%s" % (nid, node["expect"], ok)
        if not ok:
            classes = [b.get("classification") for b in geo.get("bodies") or []]
            raise FeatureError("verification failed: expect=%s, body classifications=%s, feature errors=%s"
                               % (node["expect"], classes, (geo.get("feature_health") or {}).get("errors")),
                               code="VERIFY_FAILED", node_id=nid, node_type="verify", step="analyze_surface")
        return {"node": nid, "verified": True, "summary": summary, "bodies": geo.get("body_count")}
    achieved = geo.get("achieved") or "none"
    need = node["require"]
    rank = {lvl: i for i, lvl in enumerate(CONTINUITY_LEVELS)}
    ok = achieved in rank and rank[achieved] >= rank[need]
    summary = "%s faces %s/%s achieved=%s require=%s" % (nid, node["face_a"], node["face_b"], achieved, need)
    if not ok:
        raise FeatureError("continuity check failed: achieved %s, required %s (%s)"
                           % (achieved, need, {k: geo.get(k) for k in CONTINUITY_LEVELS if k in geo}),
                           code="CONTINUITY_FAILED", node_id=nid, node_type="continuity_check", step="analyze_surface")
    return {"node": nid, "verified": True, "summary": summary}


def _advance(resp, sv, nid, ntype, op):
    """Read the resulting state_version, or map a low-level FAILED to a feature-level error."""
    status = resp.get("status")
    if status == "COMPLETED":
        nv = resp.get("stateVersion")
        return nv if nv is not None else sv
    if status == "DUPLICATE":
        nv = resp.get("last_known_state_version")
        return nv if nv is not None else sv
    err = resp.get("error") or {}
    raise FeatureError("low-level tool '%s' failed: %s" % (op.tool, err.get("message")),
                       code=err.get("code") or "TOOL_FAILED", node_id=nid, node_type=ntype, step=op.tool)
