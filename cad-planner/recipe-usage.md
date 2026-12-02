# Curvex surface recipe (usage edition)

Version: curvex-1.0 · Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0-only.
Scope: product design with hybrid surface + solid modeling in SOLIDWORKS 2026 through the `curvex`
MCP server — standalone (no other server needed). Drawings, assemblies and sheet metal are out of scope.
Every design starts with `brief`; a reference image turns "built" into "verified" (`reference`).

## brief — Understand the design before modeling (ALWAYS first)

Never "build and leave". Any request to design a product ("make me a mouse", "a bottle", "a drone
arm", anything) starts here, even a short one: a design without a brief is an average guess. Keep it
cheap: ONE message, few questions.

Questions are DERIVED for the product at hand — the categories below are worked examples, not a
limit. For any product, think through these design dimensions and ask only the ones that would
change THIS design most:
- use / ergonomics: who uses it, how it is held / worn / mounted, environment (outdoor, water, heat)
- size & internals: overall size or a size reference; parts it must contain or fit (PCB, battery,
  motor, mating parts)
- function: openings, buttons, ports, moving parts, loads
- design language + reference: minimal / technical / organic / premium / rugged; character lines
- manufacturing: injection moulding / 3D print / machining / blow moulding / casting; material
- deliverable: concept surface / shell / detailed part ready for the next step
- quality target: G1 or G2 on visible surfaces, tolerance against a reference

Protocol
1. Ask the CRITICAL questions of the category (below) in one message, max 5. Each question carries a
   one-line "why it matters" so the user learns what changes the result. Offer "not sure — you choose".
2. In the same message ask for the OPTIONAL-but-high-impact inputs, first of all a REFERENCE IMAGE
   (side/top view of a product they like, a sketch, a photo on a plain background). Say why: "with it I
   can check the final model against it and fix what differs" (see `reference`).
3. State the DEFAULTS you will use for everything not asked (one compact list), editable by the user.
4. If the user says "just do it": proceed on defaults, but say which assumptions you made.
5. Before modeling, propose 2-3 DIRECTIONS in words + key numbers (e.g. "A calm/flat: hump 34 mm at
   55%; B tense/dynamic: hump 40 mm at 62%, sharper waist; C soft/organic"). Build only the chosen one.
6. After the model: report what was verified, and name the ONE extra input that would improve it most.

Brief record (keep it in the conversation; it drives the numbers you pass to the tools)
{category, use, size{length,width,height mm}, style{language, references[], character_lines},
 function{...category fields}, manufacturing{process, material, wall_mm, draft_deg},
 deliverable{concept_surface|shell|detailed_part}, quality{continuity: G1|G2, tolerance_mm}}

Generic (any product) — critical: what it is and how it is used/held; overall size or a size reference;
design language (minimal / technical / organic / premium / rugged) + a reference; manufacturing
(injection moulding / 3D print / machining); deliverable level. Optional: reference image, existing
parts it must fit (PCB, battery, buttons), colour/material split.

Mouse — critical:
- grip: palm / claw / fingertip — sets hump height and position (palm ~60% of length, high; claw ~65%,
  medium; fingertip low and forward) — the main character of the form.
- hand length (cm) or size S/M/L — scales length/width (M: ~120 x 65 x 40 mm).
- handedness: right-ergonomic (asymmetric) / ambidextrous (symmetric).
- design language + reference: minimal-office / gaming-aggressive / organic-soft — character lines,
  surface tension, blend radii.
- connection + buttons: wired / wireless (battery volume), side buttons yes/no.
Optional: reference image (side + top), weight target, texture/grip zones, split line top/bottom.
Defaults: injection moulded ABS/PC, wall 1.5 mm, draft 1 deg on the vertical walls, G2 on the top skin,
deliverable = shell.

Electronic enclosure — critical: PCB / internal stack size; ports and their positions; sealing (IP
rating); mounting; style. Defaults: wall 2 mm, draft 1 deg, fillets >= wall.
Handheld device / remote — critical: in-hand position, screen/buttons layout, battery, size, style.
Bottle / container — critical: volume, neck finish, base stability, grip zone, process (blow moulding).
Headphone / earbud shell — critical: ear-side geometry or size, driver size, stem yes/no, style.
Handle / grip (tool, bike, kitchen) — critical: hand size, force direction, length, finger grooves,
material (overmould?).

Token rule: the brief is one message out and one back. Do not re-ask what the user already said; do not
read recipe sections the brief does not need.

## reference — Verify the model against what it should look like

A reference image (side, top or front view; plain background preferred) is optional but turns "it was
built" into "it matches". Workflow:
1. Ask which VIEW the image shows (side / top / front) if not obvious. Save its file path.
2. Build the model (directions from `brief`).
3. CHEAP CHECK FIRST — numbers, no image tokens:
   analyze_surface(mode='silhouette', view='right'|'top'|'front', reference_image='<path>')
   -> iou, aspect error, and the largest profile deviations in mm with their station along the length
   ("top edge 4.1 mm LOW at 62%"). Fix exactly those (spline points / dimensions), re-run.
4. ESCALATE ONLY WHEN NEEDED: if the numbers are ambiguous (perspective photo, iou stalls, the issue is a
   character line rather than the outline), open the overlay PNG the tool wrote (model vs reference) and
   judge visually, or ask the user.
5. Done = iou >= 0.90 (default `match_iou`) and no profile deviation above ~2% of the length, plus the
   `verification` checks. Report the final numbers.
The silhouette check compares OUTLINES, not surfaces: perspective photos, shadows and busy backgrounds
lower its reliability (the result says so). It never replaces continuity/validate checks.

## contract — Units, indices, selection specs and what "COMPLETED" means

- Units: lengths in METERS, angles in RADIANS on every tool and in the IR. Analysis results report
  millimetres and degrees in fields suffixed `_mm` / `_deg`.
- Global indices: bodies, faces and edges are numbered solid bodies first (same order as the retained
  `analyze_model`), then sheet (surface) bodies. Read them with `analyze_surface(mode='bodies'|'faces'|'edges')`
  and RE-READ after any feature that changes topology — indices are positional, not persistent ids.
- Selection specs (every selection parameter is a JSON array STRING of these):
  - `"Sketch2"` — a feature/sketch/curve/plane by its tree name;
  - `{"type":"sketch|feature|curve|surface|plane|axis","name":"..."}`;
  - `{"type":"face|edge|body","index":n}` — global index;
  - `{"type":"vertex","x":..,"y":..,"z":..}`;
  - `{"type":"sketch_segment","name":"Spline1@3DSketch1"}`, `{"type":"sketch_point","name":"Point1@3DSketch1"}`;
  - `{"type":"by_id","select_type":"EDGE","name":"","x":..,"y":..,"z":..}` — raw SelectByID2 escape hatch.
  Any spec may carry `"mark": n` to override the tool's default selection mark.
- COMPLETED means: a new feature appeared in the tree (tree diff — several surface APIs return void),
  its rebuild error code is clean (GetErrorCode2 == 0 or a warning), it is not suppressed, and the tool's
  post-condition holds (creation tools: +1 sheet body; knit with require_solid: +1 solid; trims/deletes:
  changed topology). Otherwise the tool returns FAILED with the evidence; when the document DID change
  (a feature exists but is broken) the message says so — inspect with `analyze_surface(mode='health')`.
- Two servers, one SolidWorks: Curvex serialises its own writes with a named mutex, probes the
  original server's read-only `GET /api/tool/state` around each write and remembers a document
  fingerprint. `CONTENDED` (phase before_write/after_write, write_applied no/yes/unknown) means a
  concurrent or external change was detected; every further write then returns `VERIFICATION_REQUIRED`
  until `verify_state` or `analyze_surface(mode='bodies'|'validate')` re-reads the document. This is
  detection plus serialisation, NOT absolute mutual exclusion — do not drive both servers against the
  same document at the same moment. Never blindly retry a CONTENDED call.

## surface — The surface workflow and the tools behind it

1. Frame: `add_reference_geometry` (offset planes; `plane_normal_to_curve` for sweep profiles and
   sections; `plane_through_points`).
2. Curves: 2D sketches (`create_sketch` + `add_sketch_entity(ies)`), 3D sketches
   (`create_sketch(sketch_3d=True)` + `spline_3d` / `line_3d` / `point`), or `create_curve`
   (`spline_3d`, `equation_spline_3d`, `xyz_points`, `projected`, `composite`, `helix`, `intersection`).
   Shape splines with `modify_spline` (tangency / curvature handles) BEFORE building surfaces on them.
3. Primary surfaces: `create_surface` (planar, extruded, revolved, offset, ruled, mid_surface),
   `sweep_surface` (profile mark 1, path mark 4, guides mark 2), `loft_surface` (profiles in order mark 1,
   guides mark 2), `boundary_surface` (direction 1 mark 1, direction 2 mark 2 — best control of edge
   tangency), `fill_surface` (patch inside a closed loop; contact / tangent / curvature to neighbours).
4. Modify: `trim_surface` (standard: a tool cuts the surface; mutual: surfaces cut each other; `pieces`
   are points on the regions to keep or remove), `extend_surface`, `untrim_surface`, `split_surface`
   (create face boundaries first, then trim/fill), `edit_face` (delete/patch, replace, move, intersect),
   `fillet_surface` (face fillet between two face sets — marks 2 and 4 — or an edge fillet).
5. Close and solidify: `knit_surface` (tolerance in meters, 1e-7..1e-4; `try_form_solid`,
   `require_solid`), then `thicken_surface` (thickness, side1/side2/both; `fill_volume` for a closed
   surface body) or `edit_face(operation='intersect')`.
6. Check after every topology-changing step: `analyze_surface(mode='validate', expect=...)`, and
   `analyze_surface(mode='continuity', ...)` for every boundary where smoothness matters.

Hybrid product modeling (the professional default — SOLIDWORKS Surface Modeling course, lesson 3):
- Simple, prismatic shapes are SOLID features; freeform shapes are SURFACES; the final model is a SOLID
  (material, mass, drawings, analysis). Curvex has both — no other MCP needed:
  `solid_feature` (extrude / cut incl. `up_to_surface`, revolve, sweep, loft), `solid_modify` (shell,
  draft, fillet incl. `curvature_continuous` = G2, chamfer), `surface_to_solid`, `body_ops`.
- The four hybrid moves, cheapest first:
  1. Extrude a solid UP TO a freeform surface: `solid_feature(type='extrude', end_condition='up_to_surface',
     up_to='[{"type":"body","index":n}]')` — the surface defines the top, the sketch the outline.
  2. Shape an existing solid with a surface: `surface_to_solid(operation='cut_with_surface')` (the surface
     must fully cross the solid) or `edit_face(operation='replace')` (one solid face replaced by a surface).
  3. Build a closed set of surfaces and solidify: `surface_to_solid` knit_solid / thicken_fill / intersect.
     A Move Face cannot offset an island face that lies inside another face — split + delete + rebuild
     with surfaces, or cut with an offset surface instead.
  4. Master model: one part, several bodies (`body_ops` split / combine / mirror / hide), then shell
     and detail.
- Keep construction surfaces out of the way with `body_ops(operation='hide')`; they still drive the model.
- Typical product order: outline sketches and a reference image (`reference_image`) -> main surfaces
  (boundary / loft / sweep, G2 where highlights matter) -> solid body (up-to-surface / cut / knit) ->
  shell -> draft (check with `analyze_surface(mode='draft', pull=...)`) -> G2 fillets -> details.

Rules of thumb:
- Keep boundary curves G1/G2 where the surfaces must be; continuity cannot be better than the curves.
- Prefer boundary_surface over loft when edge tangency to neighbouring faces matters; prefer fill for
  n-sided holes.
- Trim/knit gaps: knit tolerance hides gaps; a knit that needed a large tolerance still leaves tolerant
  edges — `validate` reports them (`tolerant_edges`, `max_edge_tolerance_mm`).
- Loft connectors have no API. Control twist by point order and by picking profiles consistently.

## curves — 3D splines, equation splines and spline handles

- `create_curve(type='spline_3d', points='[x1,y1,z1,...]')` builds a new 3D sketch with one
  through-point spline and returns `segment_ref` (e.g. `Spline1@3DSketch1`) — use it as a sweep path or
  a boundary curve via `{"type":"sketch_segment","name":"Spline1@3DSketch1"}`.
- `equation_spline_3d`: x/y/z expressions in `t` (SolidWorks equation syntax), range `t_start..t_end`.
- `modify_spline(sketch, segment, actions)`: `set_tangency{index, radial_deg, polar_deg, magnitude}`
  pins the tangent direction at spline point `index` (0-based); `set_curvature{index, radius}` pins the
  curvature (use it at ends meeting other surfaces for G2); `move_point`, `insert_point`,
  `delete_point`, `move_control_point`, `relax`, `simplify`, `set_weights`. `inspect` returns points,
  handles, degree and length.
- Matching a neighbouring surface: put a tangency (G1) or curvature (G2) handle at the spline end that
  meets the neighbour, then verify the resulting surface boundary with `analyze_surface(mode='continuity')`.

## quality — Reading validate, continuity, deviation and curvature

- `validate` reports SIX separate properties per body — never merge them:
  feature health (tree rebuild errors), geometric validity (Check3 faults), boundary state (open edges,
  open loops, tolerant edges), closure, watertightness (solid + Check3 clean + no open edges + Diagnose
  gaps 0), connectivity (face components). Classification: `Invalid`, `Valid open`,
  `Valid disconnected`, `Valid closed sheet`, `Watertight solid`.
  `verified` is relative to `expect`: `open` (every body a valid open sheet), `closed`, `solid`, `any`.
  An OPEN surface is VALID — do not "fix" an intended open surface.
- `continuity` gates G0 → G1 → G2 → G3 in order; a level is evaluated only if the previous passed.
  Defaults: G0 0.01 mm, G1 0.1°, G2 5 % relative curvature difference (flat floor 0.1 1/m), G3 10 %
  (an ESTIMATE from curvature rates). Sampling ~1 point/mm, 16..200 per edge. `reliable=false` means
  the normal sanity check failed on more than 10 % of samples — treat the numbers as unconfirmed.
- `deviation` measures surface-to-surface distance on a trimmed UV grid; samples whose closest point is
  not a foot point on the target (overhang past an open edge) are excluded and counted. Report max, P95
  and RMS together; a single max can come from one refinement sample. `symmetric=True` gives the
  Hausdorff distance.
- `curvature` samples principal curvatures; `min_radius_mm` is the tightest bend found on the grid, not
  a guaranteed global minimum.
- None of these replace SolidWorks' zebra / curvature displays visually; they are numeric evidence.

## forward — Authoring a curvex-1.0 Feature Graph for submit_feature_graph (whole product in few calls)

- Graph: `{"version":"curvex-1.0","units":"m","expect":"open|closed|solid|any","nodes":[...]}`. Nodes run
  in array order; a node may reference only EARLIER nodes with `{"node":"<id>"}` (optionally
  `"as"`, `"segment"`, `"mark"`). The schema is `schema://feature-graph`.
- Node → tool: plane → add_reference_geometry; sketch / sketch_3d → create_sketch + add_sketch_entity;
  curve → create_curve(type=curve); surface → create_surface(type=surface); sweep_surface, loft_surface,
  boundary_surface, fill_surface, trim_surface, extend_surface, untrim_surface, knit_surface,
  thicken_surface, fillet_surface, split_surface, edit_face → the tool of the same name with the node's
  params; verify → analyze_surface(validate); continuity_check → analyze_surface(continuity).
- Hybrid nodes (a whole product in ONE graph): solid_feature (`"feature":"extrude|cut|revolve|
  revolve_cut|sweep|sweep_cut|loft"`, e.g. extrude a sketch `"end_condition":"up_to_surface","up_to":
  {"node":"<surface id>"}`), solid_modify (`"operation":"shell|draft|fillet|chamfer"`; fillet
  `"profile":"curvature_continuous"` = G2), surface_to_solid (`cut_with_surface|knit_solid|thicken_fill|
  intersect`), body_ops (`hide|show|delete|keep|combine|split|mirror|move_copy`; mirror `"plane":"right"`),
  rename (`"target":{"node":id},"new_name":"Final_Solid"` — later references use the new name),
  save (`"file_path"`), export (`"format":"STEP","file_path"`).
- SPEED / TOKENS: every separate tool call is a full model round trip. When the steps of a design are
  known, write them as ONE graph (or one graph per phase: curves+surfaces, solid+details, checks+output)
  instead of calling the tools one by one. Use single tool calls only to explore, inspect topology
  (face/edge indices) or recover one failed node — a failed graph reports the node and how far it got.
- Sketch entities: `{"kind":"spline","points":[x1,y1,x2,y2,...]}`, `{"kind":"line","x1":..}`,
  `{"kind":"circle","cx":..,"cy":..,"radius":..}`; in sketch_3d `{"kind":"spline_3d","points":[x,y,z,...]}`.
- Put a `verify` node (or graph-level `expect`) after the step whose topology matters, and a
  `continuity_check` for each boundary that must be G1/G2. A graph without them can only prove that the
  tools ran, not that the shape is right.
- Face/edge indices inside a graph are positional: they are valid only if you know the topology at that
  point of the build. Prefer node references (features, sketches) for selections; use indices for
  faces/edges only right after a step whose topology you have just verified.

## verification — What counts as done

1. Every write returned COMPLETED (new feature, clean health, post-condition) — or the IR returned
   COMPLETED n/n.
2. `analyze_surface(mode='validate', expect=<intent>)` → `verified: true`.
3. Each smoothness requirement checked with `continuity` → `achieved` ≥ the required level, `reliable: true`.
4. Where a target shape exists (a scan, a reference surface), `deviation` within the stated tolerance.
5. Report what was NOT checked. Do not call a model finished on step 1 alone.

## coverage — What is runtime-verified and what is not

Runtime-verified in SOLIDWORKS 2026 SP4.1 (14-17.11.2026, real parts):
- Surfaces: create_surface (extruded, revolved, planar from sketch or edges, offset), sweep_surface,
  loft_surface, boundary_surface, extend_surface, trim_surface (standard), knit_surface, thicken_surface
  (incl. fill_volume), split_surface (project), edit_face (delete, replace), fillet_surface (edge),
  fill_surface (contact; tangent 0.34 deg; curvature G2 0.016 deg — prefer curvature for smooth fills), create_curve (spline_3d, equation_spline_3d, xyz_points, helix).
- Solid / hybrid: solid_feature (extrude incl. up_to_surface, through_all, through_all_both, cut, revolve,
  sweep incl. helix path, loft), solid_modify (shell, draft, chamfer, fillet incl. G2
  curvature_continuous), surface_to_solid (cut_with_surface, knit_solid, intersect), body_ops (hide,
  split, delete, mirror, combine, move_copy).
- Infrastructure / analysis: document open/activate/close/save/export (STEP), sketches, dimensions,
  edit_sketch, modify_spline inspect, submit_feature_graph (incl. hybrid nodes: solid_feature, solid_modify,
  body_ops, rename, save, export — 13-node product build in one call), rebuild_execution, analyze_surface (bodies,
  faces, edges, health, validate, continuity G0-G2, curvature, deviation, draft, edge_curvature,
  silhouette vs a reference image), automatic rollback, two-server contention guard.

Known open issues: create_surface ruled (rebuild error); untrim_surface (no feature); create_curve intersection (no
segments); edit_face move on island faces (SolidWorks limitation). Not yet tried: reference_image,
create_curve projected / composite, trim mutual.

Out of scope: SubD / xShape (no desktop SOLIDWORKS API), Alias-style CV-level Class-A editing.
