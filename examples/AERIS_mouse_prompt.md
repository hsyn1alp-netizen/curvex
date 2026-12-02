# PROJECT: AERIS – Sculpted Flow Ergonomic Mouse

## 1. ROLE AND OBJECTIVE

Act as a senior industrial designer and advanced SOLIDWORKS surface modeling engineer, working only through the Curvex MCP tools.

Design and build a sophisticated, futuristic, premium ergonomic mouse named AERIS. This is NOT a conventional computer mouse: it must look like a concept from a world-class product design studio.

The goal is to demonstrate real surface modeling:

- Boundary surfaces
- Lofted surfaces
- Swept surfaces
- 3D guide curves
- Fill surfaces
- Surface trimming
- Surface knitting
- Curvature continuity (G2 transitions)
- Organic form development

Do not create a primitive solid and round it with fillets. The form must come primarily from surface modeling.

You must create a real, editable SOLIDWORKS CAD model — not a rendered image or a visual concept.

## 2. DESIGN PHILOSOPHY

AERIS is inspired by:

1. The aerodynamic, organic geometry of a manta ray.
2. The sculptural fluidity of modern aerospace design.
3. The minimalism of premium consumer electronics.

It should look as if sculpted from a single piece of liquid metal, with a distinctive, recognizable silhouette. The form must feel fluid, organic, aerodynamic, asymmetric, elegant, premium, futuristic and minimalist.

Do NOT use: aggressive gaming-style angular shapes, RGB strips, honeycomb structures, oversized decorative grooves, excessive sharp edges, conventional symmetrical mouse geometry, or decoration for its own sake.

Visual richness must come from surface curvature, not from added details.

## 3. GLOBAL DIMENSIONS AND AXES

Approximate external dimensions (design targets):

- Overall length: 128 mm
- Maximum width: 76 mm
- Maximum height: 43 mm

Use SOLIDWORKS' native axes (do not invent another system):

- Y axis = up. Top Plane is the base; the bottom of the mouse sits at Y = 0.
- Z axis = length. The nose is at Z = 0 and the rear at about Z = -128 mm (Top Plane sketches use sketch-y = -Z).
- X axis = width (thumb side on -X for a right-handed mouse).

Right-handed design: the -X side is the thumb side; the +X side supports the ring and little fingers. The geometry must be intentionally asymmetric.

## 4. EXTERIOR GEOMETRY (most important)

### A. Front
Low and elegant, emerging from a narrow aerodynamic nose. No flat front edge. The surface rises progressively toward the upper body with smooth longitudinal curvature.

### B. Central section
A distinctive, flowing dorsal spine. A subtle change of curvature between the two click regions and the central scroll area. The spine must read as an intentional structural feature, not an attached part.

### C. Rear
The dominant visual feature: a sculptural, asymmetric palm-support dome, flowing and slightly swept back — not a hemispherical hump.

- Highest point at about 82–90 mm from the nose, at a height of 39–43 mm.

### D. Thumb side (-X)
An ergonomic thumb indentation that curves gently inward and expands toward the rear. No abrupt concave transitions; G2 wherever geometrically possible.

### E. Opposite side (+X)
A different curvature profile that supports the fingers naturally — balanced, but not symmetrical.

## 5. INTEGRATED CONTROL SURFACES

Everything stays ONE physical part: no separate buttons, wheels or covers.

- Left and right click zones: identified by subtle, shallow separation channels that follow the surface flow (no deep cuts, no rectangular outlines).
- Central scroll zone: a narrow, slightly elevated organic ridge between the click zones, with very subtle transverse tactile geometry. Part of the same body; no separate wheel.

This is an exterior industrial-design exercise, not the internal mechanism.

## 6. SURFACE MODELING WORKFLOW (work in phases)

Before starting, read get_recipe('surface'), get_recipe('quality') and get_recipe('verification'), and check which Curvex operations are runtime-verified (get_recipe('coverage')). Use only operations that actually exist; never report an operation as done if it was not executed.

Work in these phases and give a SHORT report (what was built + the measured numbers) after each one.
SPEED: build each phase with ONE submit_feature_graph call (curves, surfaces, solid features, shell, fillets, body operations, renames, checks, save and STEP export are all graph nodes — see get_recipe('forward')). Use single tools only to inspect topology (face / edge indices) between phases or to recover a failed node.

### Phase 1 — Master curves
Top-view perimeter, longitudinal center profile, left and right side profiles, several transverse sections, thumb contour, rear dome profile, scroll-spine guide curve. Curves must be intentional and controlled, not arbitrary points.

### Phase 2 — Main shell
Build the top shell with boundary or loft surfaces from the sections and guides, with controlled curvature in both directions and as few patches as possible. Prefer the most reliable route first (loft / boundary with curves in one direction); use a two-direction boundary network only if the simpler route cannot reach the form.

### Phase 3 — Side surfaces and transitions
Build the side surfaces from the same master curves and join them. Target G2; at least G1 where G2 is not practical. Avoid pinching, sudden curvature changes, bumps, wavy reflections, twisted patches and self-intersections. For filled patches, use curvature control (it reaches G2; tangent is less precise).

### Phase 4 — Closed single solid
Trim, knit and solidify. The model must end with:
- exactly ONE solid body;
- no unfinished surface bodies (delete or consume construction surfaces);
- no disconnected regions and no open boundaries — watertight.

### Phase 5 — Control details (optional)
Click-zone channels and the scroll-ridge tactile geometry, following the existing surfaces without spoiling the organic form. If a detail fails, it is rolled back automatically: keep the shell intact, skip the detail and report what was skipped.

## 7. SURFACE QUALITY VALIDATION

Zebra stripes have no API, so use Curvex's numeric equivalents and report the numbers:

- analyze_surface(mode='continuity') on the main transitions (G0 / G1 / G2),
- analyze_surface(mode='curvature') on the main faces (no unintended bumps or reversals),
- analyze_surface(mode='validate', expect='solid') for geometric validity, watertightness and body count.

Do not accept a surface just because it is connected: the main transitions must reach the continuity target.

## 8. MANUFACTURING

Keep it plausible for injection moulding: reasonable walls, smooth transitions, no unnecessary undercuts, no extremely thin regions, sensible edge radii. If time allows, check moldability with analyze_surface(mode='draft', pull='[0,1,0]'). Do not sacrifice the exterior for mechanical details.

## 9. FEATURE TREE

Keep the tree organized and rename key features with edit_feature (rename), e.g.:
Master_Profile_Curves, Top_Outline, Rear_Dome_Guides, Thumb_Contour, Boundary_Surface_Main, Side_Surface_Left, Side_Surface_Right, Central_Spine_Surface, Click_Zone_Contours, Surface_Trim, Surface_Knit, Final_Solid.

Preserve editability as much as possible.

## 10. FINAL VALIDATION AND OUTPUT

Before finishing, verify and report: external dimensions, silhouette, right-handed form, smoothness of the main transitions (numbers), spine and click-zone integration (or what was skipped), exactly one solid body, no open surfaces or geometry errors.

Save as AERIS_Sculpted_Flow_Mouse.SLDPRT and export AERIS_Sculpted_Flow_Mouse.STEP.

## 11. EXECUTION RULES

- Do not stop after the curves or after the surfaces — complete the single solid.
- Do not substitute images for CAD geometry.
- Do not simplify AERIS into a conventional mouse.
- The most important success criterion is the quality of the exterior surfaces.
