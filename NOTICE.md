# NOTICE — Curvex is a modified version of SolidPilot

**Original work:** SolidPilot (mcp-server-solidworks), Copyright (c) 2025–2026 Çağatay Bakan.
Licensed under the GNU Affero General Public License v3.0 — see [LICENSE](LICENSE) (unchanged).
The original project's Contributor License Agreement applies to contributions to the original
project only and is not part of this distribution.

**This work:** Curvex, a hybrid surface + solid modeling MCP server for SOLIDWORKS 2026 derived from SolidPilot.
Copyright (c) 2026 Hüseyin Alp for all modifications and additions made in Curvex.
It is distributed under the same license, AGPL-3.0-only. Curvex is not an official SolidPilot
release and is not endorsed by the original author.

## Modifications (AGPL-3.0 §5(a) — "prominent notices stating that you modified it")

Date of modification: November 2026.

- **Identity and isolation.** MCP server id `curvex`; execution server `CurvexExecution.exe`
  (namespace `CurvexExecution`, new project GUID) listening on port 5001 (configurable through
  app.config / `CURVEX_PORT` / `--port`); compiler package renamed `curvex_compiler` (distribution
  `curvex-curvex_compiler`); adapter configuration and log files are its own.
- **Removed** (out of scope for surface modeling): drawing, assembly and sheet-metal services and tools,
  solid feature tools (extrude, rib, edge fillet/chamfer, pattern, material), batch export,
  analysis-artifact / compare / rebuild tooling, the DXF/DWG drawing reader and their tests and
  contracts; the original solid-modeling IR vocabulary of the compiler.
- **Retained** (behaviour unchanged unless listed under *Extended*): 21 tools — ensure_ready,
  open_new_part, open_document, activate_document, save_document, close_document, verify_state,
  create_sketch, edit_sketch, add_sketch_entity, add_sketch_entities, add_sketch_constraint,
  add_dimension, add_reference_geometry, modify_dimension, edit_feature, analyze_model, get_selection,
  export_document, submit_feature_graph, get_recipe.
- **Extended:** create_sketch (3D sketches; face index includes sheet faces), add_sketch_entity
  (spline_3d, line_3d, point), add_reference_geometry (plane normal to curve, plane through points);
  body summaries report sheet bodies; every automatic sketch exit is 3D-aware; COM attach failures of
  any kind are reported as COM_ATTACH_FAILED; adapter errors are raised as MCP `ToolError` so their
  message reaches the model.
- **Added:** 16 surface tools (analyze_surface, create_curve, modify_spline, create_surface,
  sweep_surface, loft_surface, boundary_surface, fill_surface, trim_surface, extend_surface,
  untrim_surface, knit_surface, edit_face, fillet_surface, split_surface, thicken_surface); the
  RunSurfaceWrite verification pipeline; numeric continuity / deviation / curvature analysis; the
  two-server SyncGuard (named mutex, original state probe, document fingerprint, CONTENDED and
  VERIFICATION_REQUIRED); the curvex-1.0 surface IR (schema, validator, lowering, compiler, tests);
  Windows build / install / verification scripts and the Turkish guide.

Files carrying modified or new code start with the line
`Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0` (or a test-file equivalent).

## Your obligations when you share or host it (summary, not legal advice)

- Keep LICENSE, this NOTICE and the copyright lines.
- If you convey Curvex (give someone the ZIP, publish it), you must provide the complete
  corresponding source under AGPL-3.0 — the release ZIP *is* the source; keep it that way.
- AGPL §13: if you run a modified version and let other people interact with it **over a network**,
  you must offer those users the corresponding source of the version you run.
- A closed-source / proprietary use needs a separate license from the original copyright holder.
