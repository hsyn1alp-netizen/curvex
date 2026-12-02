# Curvex architecture

Curvex keeps SolidPilot's four layers; the vocabulary is hybrid: surface tools plus the solid features a real product needs, in one part.

| Layer | Path | Role |
|---|---|---|
| Planner contracts | `cad-planner/` | `contracts/feature-graph.schema.json` (curvex-1.0 surface IR + capability registry), `recipe-usage.md` (served as `recipe://usage/*` and `get_recipe`) |
| Compiler | `compiler/solidworks/curvex_compiler/` | Deterministic: validate → lower → resolve `{"node": id}` references → execute through an injected `ExecutionPort`. No MCP / HTTP / COM imports. Verification nodes (`verify`, `continuity_check`) gate the build. |
| Execution server | `execution/solidworks/CurvexExecution/` | C# .NET 4.8, OWIN self-host on `localhost:5001`, single STA thread, `OperationGuard` (state_version + idempotency), `SyncGuard` (two-server safety), `ExecLog`. |
| MCP adapter | `adapters/claude/` | MCP SDK v2 stdio server `curvex`; 37 tools; auto-starts the execution server; resyncs state_version; raises `ToolError` so CAD errors reach the model. |

## Execution server files

- `Services/SolidWorksService*.cs` — retained core / sketch / feature / analyze services (dropped:
  Drawing, Assembly, SheetMetal), plus:
  - `SurfaceCore.cs` — global topology enumeration (solid then sheet bodies), selection specs with marks,
    `RunSurfaceWrite` (tree diff + `GetErrorCode2` health + body-count post-conditions), `RunSurfaceRead`,
    document fingerprint.
  - `Surface.cs` — create_surface, sweep, loft, boundary, fill, trim, extend, untrim, knit, edit_face,
    fillet, split, thicken.
  - `Curve.cs` — create_curve, modify_spline.
  - `SurfaceAnalyze.cs` — bodies/faces/edges, health, six-property validate, continuity G0–G3,
    deviation, curvature (computed from point / normal / closest-point evaluations).
  - `SwLit.cs` — every SolidWorks enum literal with `// enum=… member=…` tags, checked against the real
    swconst.dll by `tools/check-swconst.ps1` (via `tools/swconst-literals.json`).
- `Infrastructure/SyncGuard.cs` — named mutex, read-only probe of the original's `/api/tool/state`,
  document fingerprint, `CONTENDED` / `VERIFICATION_REQUIRED`.
- REST: `POST /api/tool/execute`, `GET /api/tool/state`, `GET /api/tool/sync`, `GET /health`,
  `POST /ensure_ready`.

## Tests

`python tests/run_tests.py` runs everything that does not need SolidWorks: adapter contract + HTTP
client tests, curvex_compiler unit + schema-contract tests, swconst-literal sync, PowerShell parse, C#
compile + SyncGuard contract tests (when Mono/Roslyn is available), and the MCP stdio smoke test (when an
execution server is reachable). `tests/runtime_smoke.py` is the live-SOLIDWORKS geometry test.
