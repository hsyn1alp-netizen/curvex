# Curvex test report

## Revision 7 (29.11.2026) — renamed to Curvex, fresh install, hybrid Feature Graph

- Fresh install from the release ZIP into an empty folder with INSTALL.bat: venv, NuGet restore
  (online), CurvexExecution.exe build, .env, Claude Desktop registration ('curvex', legacy
  'solidpilot2' removed) — PASS; ensure_ready attached to SOLIDWORKS 2026.
- Hybrid IR: the mouse shell (side-profile surface -> extrude up_to_surface -> delete construction
  surface -> G2 fillet -> 1.5 mm shell -> 2 renames -> verify solid -> save SLDPRT -> export STEP) in ONE
  submit_feature_graph call: COMPLETED 13/13 nodes, 15 execution calls, about 2 minutes; watertight solid
  verified; renamed features present in the tree; SLDPRT + STEP written. The same build done tool by tool
  needed ~15 separate model round trips.


## Revision 6 (18.11.2026) — route ladders for ruled / untrim / intersection

Each command tries its native feature first and falls back to an alternative route; every result
names the route (details.route / details.attempts).
| Command | Runtime result |
|---|---|
| untrim_surface, holed sheet face | PASS — native Untrim (Yüzey-Kırpmayı Geri Al3), area +714.8 mm2 = the hole |
| untrim_surface, circular fill patch | PASS — native gave no feature twice; kernel route (CreateSheetFromSurface over the UV box) built the untrimmed patch (+219 mm2) |
| create_surface ruled, straight sheet edge | native (3 variants) rebuild error; kernel CreateRuledSurfaceFromEdge status -1; loft edge+sketch rejected; boundary edge+sketch CRASHED SOLIDWORKS -> removed. New route (two 3D sketches + sketch-to-sketch loft) compiled, NOT yet runtime-tested |
| create_curve intersection | kernel route (GetIntersectionEdges2 -> 3D sketch) compiled, NOT yet runtime-tested |


## Revision 5 (18.11.2026) — fill_surface tangent / curvature control

Test: curved extruded sheet, Ø30 hole (split line + delete face), fill on the hole edge.
| Route | tangent | curvature |
|---|---|---|
| boundary arrays + VFaces (direction faces) | 5.45 deg (ignored) | 5.45 deg (ignored) |
| contact, then IFillSurfaceFeatureData.SetCurvatureControl + ModifyDefinition | 0.34 deg | not applied (0 set) |
| selection marks 513 / 1025, null arrays | 0.34 deg | **0.016 deg** |
Independent analyze_surface(continuity): curvature patch G1 max 0.016 deg, **G2 achieved**; tangent patch
G1 max 0.34 deg (mean 0.21) — above the 0.1 deg G1 tolerance, reported as below_target. Contact unchanged.
Fixes found on the way: stale COM pointers after build/delete (RPC_E_DISCONNECTED) -> persistent
references; EvaluateAtPoint normal index in trim (0..2, was 3..5). Route order now by control type
(curvature: marks first -> one attempt). File: config/test/fill_G2_test.SLDPRT.


## Revision 4 (17.11.2026) — design-first workflow, reference verification, compact output

No new tools (still 43). Added: MCP server instructions (design principles), recipe sections `brief`
and `reference`, analyze_surface mode `silhouette`, compact success echo (CURVEX_VERBOSE=1 = full).

Offline: silhouette core unit-tested on synthetic shapes — 10 mm taller reference measured 9.92 mm;
identical outline IoU 1.000; mirrored wedge detected (mirrored=true); dark background handled.
Adapter contract, pytest, curvex_compiler, swconst checks PASS.

Runtime, SOLIDWORKS 2026 SP4.1 — product test "mouse, palm grip, M size, minimal, shell":
| Step | Result |
|---|---|
| side-profile surface → extrude up_to_surface → G2 fillet R7 → shell 1.5 mm | Watertight solid, 22.0 cm3 |
| silhouette vs reference side view (round 1) | IoU 0.949, max dev 3.01 mm (top edge low at 97.6 %), verified=false |
| revision: spline points moved by the reported deviations (modify_spline, 5 points) | downstream rebuilt, solid valid |
| silhouette (round 2) | IoU 0.990, max dev 0.30 mm (1 px), verified=true |
| get_recipe('brief') served; compact echo shows only `changed` | PASS |

Files: config/test/mouse_v1.SLDPRT, mouse_v2_reference_matched.SLDPRT, mouse_reference_side.png (+ overlay).


## Revision 3 (17.11.2026) — runtime results, SOLIDWORKS 2026 SP4.1

All runs through the Curvex MCP tools on real parts (no computer use); numbers are measured values.

| Test | Result | Evidence |
|---|---|---|
| trim_surface standard (vertical surface trims an extruded spline sheet) | PASS | Yüzey-Budama3, area 10 374.6 → 7 247.3 mm²; route select_by_id (ray route built no feature) |
| trim fix 1 | — | PostTrimSurface returned null while the feature existed → now found in the tree |
| trim fix 2 | — | post-condition now also accepts a surface-AREA change (a trim keeps face/edge counts) |
| boundary_surface, 2 splines in direction 1 | PASS | Sınır-Yüzey1, +1 sheet body, 4 255.9 mm² |
| solid_feature cut through_all_both | PASS | removed 5 654.9 mm³ = π·6²·50 (both sides) |
| solid_modify fillet curvature_continuous | PASS | bspline fillet faces; continuity G2 (edge k 0.54 1/m vs 0 flat) |
| control: circular fillet R2 | correctly G1 | k 500 1/m vs 0 → G2 fails |
| surface_to_solid intersect (box + boundary surface + Front Plane) | PASS | Kesiş1, 1 → 3 solid bodies, volume conserved |
| surface_to_solid knit_solid (capped extrude + planar end) | PASS | Yüzey-Dik1 + Kalınlaştır1 fallback, 37 699.1 mm³ = π·20²·30 |
| create_curve xyz_points | PASS | Eğri1 |
| create_curve helix + solid sweep (spring) | PASS | Helis/Spiral1, Süpür1, wire 2 962 mm³ |
| save → close → open → activate document | PASS | yay_test.SLDPRT |
| create_surface planar from an open edge | PASS | Yüzey-Düzlem1 |
| submit_feature_graph (sketch, plane, sketch, loft, verify) | PASS | 6/6 nodes, Yüzey-Loft1, expect=open verified |

Open: fill_surface tangent (G0), ruled, untrim, intersection curve, reference_image,
projected/composite curves, trim mutual.

Sandbox note: the MCP stdio smoke test's REST round trip needs the Windows exe and fails in the Linux
sandbox by design; contract, pytest, curvex_compiler and swconst checks PASS.


## Revision 2 (16.11.2026) — hybrid modeling

- 43 tools (37 + solid_feature, solid_modify, surface_to_solid, body_ops, reference_image, rebuild_execution);
  analyze_surface gained `draft` and `edge_curvature`.
- Offline: C# compiles with 0 errors against the real SOLIDWORKS 2026 SP4.1 interop (34.4.1.1011);
  adapter contract 43 tools in sync; pytest suite PASS; curvex_compiler PASS; swconst literals in sync.
- Runtime (SOLIDWORKS 2026 SP4.1, 14.11.2026): see README_TR section 1 for the per-tool status. The
  revision-2 tools are compiled but NOT yet runtime-tested.

---

# Curvex — test report for this delivery (sandbox, 2026-11-13)

Environment: Linux sandbox, **no SOLIDWORKS, no Windows**. Python 3.13, MCP SDK 2.3.0; Mono 6.12 (Roslyn csc,
.NET 4.8 reference assemblies, xbuild); PowerShell 7.6 (syntax checks only).

## Evidence levels

| Level | Result | How |
|---|---|---|
| Source complete | PASS | 37 tools (21 retained, 16 new, 3 extended); contract tests below |
| Compiled | PASS (sandbox) | `CurvexExecution` compiled with Roslyn against the .NET 4.8 reference assemblies, the bundled OWIN/WebApi/Newtonsoft DLLs and the **real** `SolidWorks.Interop.sldworks.dll` 34.3.2.3 (SOLIDWORKS 2026) → 0 errors, 0 warnings (CS1701 binding notes only). `CurvexExecution.sln` also builds with xbuild. `swconst.dll` is not available offline: a compile-only stub (fake values) satisfied the enum names used by the retained original code. **The shipped build must be made on Windows with build.ps1** (real swconst + literal check). |
| MCP connection | PASS (sandbox) | MCP stdio handshake against `adapters/claude/server.py`; 37 tools; resources; REST round trip to the C# server hosted under Mono on port 5001 (clean COM_ATTACH_FAILED without SOLIDWORKS); IR compiled and executed op-by-op until the first COM call |
| SOLIDWORKS runtime tested | NOT DONE | needs SOLIDWORKS: `verify-installation.ps1` (L4) |
| Geometry validated | NOT DONE | needs SOLIDWORKS: `verify-installation.ps1 -RuntimeSmoke` (L5) |

## Curvex suites (`python tests/run_tests.py ...`)

```
PASS adapter contract (37 tools, resources)
     OK - 37 tools in sync (server.py <-> tool-schemas.json); 9 resources + 1 template in sync (URIs resolve, sections match recipe-usage.md)
PASS adapter test suite (pytest)
     5 passed in 0.80s
PASS curvex_compiler unit + schema contract
     OK
PASS swconst-literals.json in sync
     swconst-literals.json in sync (51 literals)
PASS PowerShell scripts parse
     all PowerShell scripts parse
PASS C# execution server compiles (Roslyn, .NET 4.8 refs, SW2026 interop)
PASS SyncGuard test compiles
PASS SyncGuard contract (CONTENDED / VERIFICATION_REQUIRED)
     ALL SYNCGUARD TESTS PASSED
PASS MCP stdio smoke (handshake, 37 tools, REST round trip)
     Tool 'analyze_surface' failed: 'Error executing tool analyze_surface: CAD operation failed | code=COM_ATTACH_FAILED | message=SolidWorks process not found or CO
```

- curvex_compiler: Ran 21 tests in 0.002s (unit + schema contract)
- SyncGuard contract (C#, against a fake original server on port 5000): 12/12 — clean write; fingerprint
  mismatch → CONTENDED before_write write_applied=no; latch → VERIFICATION_REQUIRED; acknowledge clears;
  original state_version moved during a write → CONTENDED after_write write_applied=yes (real state_version
  kept); failed write under contention → write_applied=unknown; context tools allowed while latched; original
  unreachable → no false contention.

## Original SolidPilot

- Regression suites of the original, run on a COPY (so no cache files are written into the original):
  adapter 6 passed in 0.82s, compiler 53 passed in 0.19s, drawing 1 passed in 0.09s.
- Original tree before vs after the whole build: 130/130 files byte-identical (SHA-256 manifest).

## Findings worth knowing

- MCP SDK 2.3 masks the message of any exception other than `ToolError` ("Error executing tool X").
  Curvex raises `ToolError` so CAD error codes reach the model. The original adapter raises
  `RuntimeError` and is likely affected by the same masking; it was not modified.
