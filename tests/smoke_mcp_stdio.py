# Curvex (c) 2026, derived from SolidPilot (c) Çağatay Bakan — AGPL-3.0-only.
# Curvex — MCP stdio smoke test.
# Launches adapters/claude/server.py exactly as Claude Code does (stdio), performs the MCP handshake and:
#   1. checks the server identity and that all 43 Curvex tools are listed (and no original-only tool);
#   2. reads the recipe index resource;
#   3. calls get_recipe (adapter-only, no SolidWorks needed);
#   4. calls submit_feature_graph with an INVALID graph (must fail in validation, no CAD call);
#   5. calls analyze_surface(mode='bodies') — reaches the C# execution server over REST. Without SolidWorks
#      this must come back as a clean COM_ATTACH_FAILED; with SolidWorks it returns the body list.
# Usage: python tests/smoke_mcp_stdio.py [--python <venv python>] [--expect-solidworks]
import argparse
import asyncio
import json
import os
import sys

from mcp import ClientSession
from mcp.client.stdio import StdioServerParameters, stdio_client

HERE = os.path.dirname(os.path.abspath(__file__))
SERVER = os.path.normpath(os.path.join(HERE, "..", "adapters", "claude", "server.py"))
EXPECTED = sorted("""ensure_ready open_new_part open_document activate_document save_document close_document verify_state
create_sketch edit_sketch add_sketch_entity add_sketch_entities add_sketch_constraint add_dimension add_reference_geometry
modify_dimension edit_feature analyze_model get_selection export_document submit_feature_graph get_recipe
analyze_surface modify_spline create_curve create_surface sweep_surface loft_surface boundary_surface fill_surface
trim_surface extend_surface untrim_surface knit_surface edit_face fillet_surface split_surface thicken_surface
solid_feature solid_modify surface_to_solid body_ops reference_image rebuild_execution""".split())
ORIGINAL_ONLY = ["extrude_feature", "create_drawing", "add_mate", "sheet_metal_feature", "save_analysis"]


def text_of(res):
    return "\n".join(getattr(c, "text", "") for c in (res.content or []))


async def main(py, expect_sw):
    failures = []

    def check(cond, name, detail=""):
        print(("PASS " if cond else "FAIL ") + name + (("  [" + detail + "]") if detail and not cond else ""))
        if not cond:
            failures.append(name)

    params = StdioServerParameters(command=py, args=[SERVER], cwd=os.path.dirname(SERVER))
    async with stdio_client(params) as (read, write):
        async with ClientSession(read, write) as session:
            init = await session.initialize()
            check(init.server_info.name == "curvex", "server identity is 'curvex'", init.server_info.name)
            tools = sorted(t.name for t in (await session.list_tools()).tools)
            check(tools == EXPECTED, "43 Curvex tools listed", f"got {len(tools)}: diff={sorted(set(tools) ^ set(EXPECTED))}")
            check(not any(t in tools for t in ORIGINAL_ONLY), "original-only tools are not exposed")
            res = await session.list_resources()
            uris = [str(r.uri) for r in res.resources]
            check("recipe://usage/surface" in uris and "schema://feature-graph" in uris, "surface recipe + schema resources listed")
            idx = await session.read_resource("recipe://usage/index")
            body = "".join(getattr(c, "text", "") for c in idx.contents)
            check("Curvex" in body, "recipe index readable")
            r = await session.call_tool("get_recipe", {"section": "quality"})
            check(not r.is_error and "Watertight solid" in text_of(r), "get_recipe('quality') served")
            r = await session.call_tool("submit_feature_graph", {"graph": json.dumps({"nodes": [{"id": "a", "type": "extrude"}]}), "fresh_document": False})
            check("VALIDATION_FAILED" in text_of(r) and "no execution performed" in text_of(r), "invalid IR rejected before any CAD call", text_of(r)[:200])
            graph = {"version": "curvex-1.0", "units": "m", "nodes": [
                {"id": "p1", "type": "sketch", "on": "front", "entities": [{"kind": "spline", "points": [-0.05, 0, 0, 0.02, 0.05, 0]}]},
                {"id": "s1", "type": "surface", "surface": "extruded", "sketch": {"node": "p1"}, "depth": 0.02},
                {"id": "v1", "type": "verify", "expect": "open"}]}
            r = await session.call_tool("submit_feature_graph", {"graph": json.dumps(graph), "fresh_document": False})
            t = text_of(r)
            if expect_sw:
                check("COMPLETED" in t, "valid IR built in SolidWorks", t[:300])
            else:
                check("FAILED" in t and "node p1" in t and "COM_ATTACH_FAILED" in t,
                      "valid IR compiled and executed op-by-op over REST (stops at node p1 without SolidWorks)", t[:300])
            print("    submit_feature_graph ->", t[:200].replace("\n", " "))
            r = await session.call_tool("analyze_surface", {"mode": "bodies"})
            t = text_of(r)
            if expect_sw:
                check(not r.is_error and "COMPLETED" in t, "analyze_surface reached SolidWorks", t[:300])
            else:
                check("COM_ATTACH_FAILED" in t or "COMPLETED" in t, "analyze_surface reached the C# execution server over REST", t[:300])
            print("    analyze_surface ->", t[:240].replace("\n", " "))
    print("SMOKE OK" if not failures else f"SMOKE FAILED: {failures}")
    return 0 if not failures else 1


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--python", default=sys.executable)
    ap.add_argument("--expect-solidworks", action="store_true")
    a = ap.parse_args()
    sys.exit(asyncio.run(main(a.python, a.expect_solidworks)))
