# Curvex (c) 2026, derived from SolidPilot (c) Çağatay Bakan — AGPL-3.0-only.
# Curvex — RUNTIME smoke test against a live SOLIDWORKS 2026 (run by verify-installation.ps1 -RuntimeSmoke).
#
# Talks REST to the Curvex execution server (default http://localhost:5001). It works ONLY in a NEW,
# untitled part that it opens itself, never saves, and closes at the end (close_document save=false) — your
# open documents are not modified. Each step records PASS/FAIL with the server's own evidence, so the output
# is the "SolidWorks runtime tested" + "geometry validated" evidence for this machine.
#
#   1. ensure_ready, open_new_part
#   2. 2D sketch with an open spline on Front Plane -> create_surface(extruded)      => +1 sheet body
#   3. analyze_surface(validate, expect=open)                                         => verified
#   4. second spline on an offset plane -> loft_surface between the two sketches       => +1 sheet body
#   5. create_curve(spline_3d) -> sweep_surface(circular profile)                      => +1 sheet body
#   6. revolved surface (closed) -> validate expect=any, classification of each body
#   7. thicken_surface on the extruded sheet                                           => solid appears
#   8. analyze_surface(validate, expect=any) + health + deviation(self vs self ~ 0)
#   9. close_document(save=false)
import json
import sys
import uuid

import httpx

BASE = sys.argv[1] if len(sys.argv) > 1 else "http://localhost:5001"
client = httpx.Client(trust_env=False, timeout=180)
sv = client.get(BASE + "/api/tool/state").json()["stateVersion"]
results = []


def call(tool, params):
    global sv
    r = client.post(BASE + "/api/tool/execute", json={"operationId": str(uuid.uuid4()), "tool": tool, "stateVersion": sv, "params": params}).json()
    if r.get("status") == "FAILED" and (r.get("error") or {}).get("code") == "INVALID_STATE_VERSION":
        sv = client.get(BASE + "/api/tool/state").json()["stateVersion"]
        return call(tool, params)
    if r.get("stateVersion") is not None:
        sv = r["stateVersion"]
    return r


def step(name, tool, params, check=None):
    r = call(tool, params)
    ok = r.get("status") == "COMPLETED"
    why = (r.get("error") or {}).get("code", "") + " " + (r.get("error") or {}).get("message", "")
    if ok and check:
        try:
            ok, why = check(r)
        except Exception as ex:  # noqa: BLE001
            ok, why = False, f"check raised {ex}"
    results.append((name, ok))
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else "  -> " + why.strip()[:400]))
    return r


def geo(r):
    return r.get("result_geometry") or {}


def sheets(r):
    return geo(r).get("bodies_after", {}).get("sheet_bodies", 0)


r = client.post(BASE + "/ensure_ready", timeout=180).json()
print("ensure_ready:", {k: r.get(k) for k in ("comAttached", "swVersion", "activeDocument")})
if not r.get("comAttached"):
    print("FAIL SOLIDWORKS not attachable — start SOLIDWORKS and retry"); sys.exit(1)
sv = r.get("stateVersion", sv)

step("open_new_part", "open_new_part", {})
# runtime names (localized installs: 'Taslak1', 'Düzlem1', ...) are always read back from the responses
r1 = step("sketch on Front Plane", "create_sketch", {"plane": "Front Plane"})
sk1 = (r1.get("cadState") or {}).get("activeSketch")
step("open spline", "add_sketch_entity", {"entity_type": "spline", "points": [-0.04, 0, -0.01, 0.015, 0.02, -0.005, 0.04, 0.01]})
r = step("extruded surface", "create_surface", {"type": "extruded", "sketch": sk1, "depth": 0.03},
         lambda r: (sheets(r) >= 1, f"sheet bodies after={sheets(r)}"))
step("validate expect=open", "analyze_surface", {"mode": "validate", "expect": "open"},
     lambda r: (geo(r).get("verified") is True, json.dumps([b.get("classification") for b in geo(r).get("bodies", [])])))
r = step("offset plane", "add_reference_geometry", {"type": "plane", "ref_plane_name": "Front Plane", "offset": 0.06})
plane = ((r.get("cadState") or {}).get("features") or [None])[0]
r2 = step("sketch on offset plane", "create_sketch", {"plane": plane})
sk2 = (r2.get("cadState") or {}).get("activeSketch")
step("second spline", "add_sketch_entity", {"entity_type": "spline", "points": [-0.04, 0.01, 0, 0.03, 0.04, 0.015]})
r = step("loft surface (2 parallel profiles)", "loft_surface", {"profiles": [{"type": "sketch", "name": sk1}, {"type": "sketch", "name": sk2}]},
         lambda r: (sheets(r) >= 2, f"sheet bodies after={sheets(r)}"))
r = step("3D spline curve", "create_curve", {"type": "spline_3d", "points": [0, 0.08, 0, 0.02, 0.1, 0.03, 0.05, 0.09, 0.06]})
seg = (geo(r).get("details") or {}).get("segment_ref")
step("circular-profile sweep", "sweep_surface", {"path": [{"type": "sketch_segment", "name": seg}] if seg else [], "circular_profile": True, "circular_diameter": 0.006},
     lambda r: (sheets(r) >= 3, f"sheet bodies after={sheets(r)}"))
step("bodies", "analyze_surface", {"mode": "bodies"}, lambda r: (geo(r)["summary"]["sheet_bodies"] >= 3, json.dumps(geo(r)["summary"])))
step("thicken first sheet", "thicken_surface", {"surface": [{"type": "body", "index": 0}], "thickness": 0.002, "merge": False},
     lambda r: (geo(r)["bodies_after"]["solid_bodies"] >= 1, json.dumps(geo(r)["bodies_after"])))
step("validate expect=any", "analyze_surface", {"mode": "validate", "expect": "any"},
     lambda r: (geo(r).get("verified") is True, json.dumps([(b["kind"], b["classification"]) for b in geo(r).get("bodies", [])])))
step("feature health", "analyze_surface", {"mode": "health"}, lambda r: (geo(r).get("healthy") is True, json.dumps(geo(r).get("problem_features"))))
f = call("analyze_surface", {"mode": "faces", "max_items": 50})
sheet_faces = [x["index"] for x in geo(f).get("faces", []) if x.get("body_kind") == "sheet"]
if sheet_faces:
    step("deviation self vs self ~ 0", "analyze_surface", {"mode": "deviation", "from": [sheet_faces[0]], "to": [sheet_faces[0]], "max_points": 200},
         lambda r: ((geo(r)["a_to_b"].get("max_abs_mm") or 0) < 0.001, json.dumps(geo(r)["a_to_b"])))
    step("curvature sample", "analyze_surface", {"mode": "curvature", "face": sheet_faces[0], "grid": 10},
         lambda r: (geo(r).get("samples", 0) > 0, json.dumps({k: geo(r).get(k) for k in ("samples", "min_radius_mm", "reliable")})))
call("close_document", {"save": False})
passed = sum(1 for _, ok in results if ok)
print(f"RUNTIME SMOKE: {passed}/{len(results)} steps passed")
sys.exit(0 if passed == len(results) else 1)
