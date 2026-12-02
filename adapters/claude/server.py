# Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0-only. See NOTICE.md.
# This file is the Curvex MCP adapter (server id `curvex`). It is derived from the original
# SolidPilot adapter: the retained tools keep their original behaviour and docstrings; dropped tools
# (drawing, assembly, sheet metal, solid features, artifact/compare tooling) were removed; the
# surface tools below the retained block are new. It runs as an independent process with its own
# config (.env next to this file) and talks to its own execution server (default port 5001).
import inspect
import json
import os
import uuid
from typing import Annotated, Literal
from pydantic import Field
from mcp.server import MCPServer
from mcp.server.caching import CacheHint
from mcp.server.mcpserver.exceptions import ResourceError, ToolError
from execution_client import call_tool, get_state, ensure_ready as _ensure_ready, ExecutionLayerError
from response_mapper import map_response
# NOTE: curvex_compiler is reached via `from ir_execution_port import run_feature_graph` imported
# LAZILY inside submit_feature_graph — a missing compiler tree degrades to a clean tool error
# instead of killing the whole MCP server at startup.

# P0.4 MCP hardening (inherited): discriminators are `Literal[...]` (invalid values rejected at the
# MCP schema level, before any REST/COM round-trip) and numeric params carry Pydantic `Field`
# constraints. Selection lists are JSON STRINGS (like the original's `points`) and are parsed here,
# so a malformed list fails in the adapter with a clear message instead of deep in SolidWorks.
# Editing this file requires reconnecting the `curvex` MCP server (no hot-reload).

# Every tool is registered with `structured_output=False`: all return a `str`, and the SDK's
# structured mirror would only repeat the same string (2.00x wire cost, measured upstream).

# Cache hints for the resource surface (SEP-2549). One value covers every resource; the recipe is
# re-read from disk on every read, so edits go live without a reconnect.
_RECIPE_CACHE = CacheHint(ttl_ms=3_600_000, scope="public")  # 1 h
# Server instructions: sent once per session, so they stay SHORT (token cost on every session) and
# point to the recipe sections instead of repeating them.
_INSTRUCTIONS = """Curvex — product design in SOLIDWORKS 2026 with hybrid surface + solid modeling.
Design principles — follow them on EVERY product/design request, whatever the product is:
1. Understand first, never "build and leave". Before any modeling tool, work out what the product is
   and ask the user the questions THAT product needs (you derive them; templates in
   get_recipe('brief') are only examples). Cover: use/ergonomics, size and internals, function,
   design language + reference, manufacturing, deliverable, quality target. ONE message, max 5
   critical questions, each with one line on why it changes the design, a "you choose" option,
   and the defaults you will use for the rest. Users do not know what to tell an AI — teach them.
2. Ask for a REFERENCE IMAGE (optional, high impact: "so I can check the model against it").
   Propose 2-3 design directions with key numbers; build only the chosen one. If the user says
   "just do it", proceed on stated defaults.
3. Verify against intent: with a reference image run analyze_surface(mode='silhouette') and fix
   the reported deviations; always validate (+ continuity where smoothness matters) before "done".
   Report what was verified and the ONE extra input that would improve the design most.
4. Precise, not wasteful: plan, then build with submit_feature_graph — one graph per design phase
   (curves+surfaces, solid+shell+fillets, checks+save/STEP) instead of many single tool calls (each
   call is a full round trip). Single tools are for inspecting topology or recovering one failed
   node. Don't re-list faces/edges or re-read what you already have.
5. Always a second route: cheap numeric check first; if ambiguous or below target, escalate
   (another route/parameters, the overlay image, or ask). Quality decides, not token saving.
   Failed writes roll back automatically, so another route is safe.
Units: meters / radians. Never claim what a tool result does not show."""

mcp = MCPServer(
    "curvex",
    instructions=_INSTRUCTIONS,
    cache_hints={
        "resources/read": _RECIPE_CACHE,
        "resources/list": _RECIPE_CACHE,
        "resources/templates/list": _RECIPE_CACHE,
    },
)

# Tracks state_version in memory. Starts at 0, updated after every response.
# Auto-resyncs from the execution layer on an INVALID_STATE_VERSION mismatch
# (e.g. the execution server was restarted after a rebuild).
_state_version: int = 0


def _next_operation_id() -> str:
    return str(uuid.uuid4())


def _update_state_version(response: dict) -> None:
    global _state_version
    sv = response.get("stateVersion")
    if sv is not None:
        _state_version = sv


def _is_state_mismatch(response: dict) -> bool:
    if response.get("status") != "FAILED":
        return False
    return (response.get("error") or {}).get("code") == "INVALID_STATE_VERSION"


def _call(tool_name: str, params: dict) -> str:
    """Send a tool call to the execution layer.

    If the server reports an INVALID_STATE_VERSION mismatch (it was restarted and its
    state_version reset while this adapter kept its old value), fetch the authoritative
    state_version and retry once with a fresh operation_id. That is the ONLY retry: CONTENDED,
    VERIFICATION_REQUIRED and every CAD failure are returned as-is — never blindly retried.
    """
    global _state_version
    try:
        response = call_tool(tool_name, _next_operation_id(),
                             _state_version, params)
        if _is_state_mismatch(response):
            _state_version = get_state()
            response = call_tool(
                tool_name, _next_operation_id(), _state_version, params)
    except ExecutionLayerError as ex:
        # Transport-level failure (server down and auto-start failed, timeout, HTTP error): a
        # ToolError so the model sees WHY (the SDK masks any other exception type).
        raise ToolError(f"execution layer unavailable | {ex}") from None
    _update_state_version(response)
    return map_response(response)


def _json_list(value: str, name: str):
    """Parse a JSON-string list parameter ('' / '[]' -> None). Raises a clear error on bad JSON."""
    if value is None:
        return None
    text = value.strip() if isinstance(value, str) else value
    if text in ("", "[]", None):
        return None
    if not isinstance(text, str):
        return text
    try:
        parsed = json.loads(text)
    except ValueError as ex:
        raise ToolError(f"{name} must be a JSON array string: {ex}") from None
    if isinstance(parsed, (dict, str, int)):
        parsed = [parsed]
    return parsed


def _clean(params: dict) -> dict:
    """Drop None values so the execution layer applies its own documented defaults."""
    return {k: v for k, v in params.items() if v is not None}


# ---------------------------------------------------------------------------
# Tool: ensure_ready  (lifecycle / bootstrap — not a state-versioned CAD op)
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def ensure_ready() -> str:
    """Bring the SolidWorks environment up and confirm it is ready to use.

    Starts the execution server if it isn't running, and launches SolidWorks if it is closed
    (just attaches if it's already open). Does NOT open or create any document — use
    open_new_part for that. Safe to call anytime; idempotent. Call this first at the start of a session, or
    whenever a tool fails with a connection / COM-attach error."""
    global _state_version
    try:
        body = _ensure_ready()
    except ExecutionLayerError as ex:
        raise ToolError(f"execution layer unavailable | {ex}") from None
    if not body.get("comAttached"):
        raise ToolError(
            "SolidWorks is not ready | "
            f"launch_error={body.get('launchError') or body.get('ensureError')}"
        )
    sv = body.get("stateVersion")
    if sv is not None:
        _state_version = sv
    return (
        f"READY | server=UP | "
        f"com_attached={body.get('comAttached')} | "
        f"sw_launched={body.get('swLaunched')} | "
        f"active_document={body.get('activeDocument')} | "
        f"sw_version={body.get('swVersion')} | "
        f"state_version={body.get('stateVersion')}"
    )


# ---------------------------------------------------------------------------
# Tool: open_new_part
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def open_new_part(template_path: str = "") -> str:
    """Open a new SolidWorks part document.
    For a NEW PRODUCT design: brief the user first (product-specific questions, reference image,
    directions — see the server instructions / get_recipe('brief')) unless that is already done."""
    params = {}
    if template_path:
        params["template_path"] = template_path
    return _call("open_new_part", params)


# ---------------------------------------------------------------------------
# Tool: open_document
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def open_document(file_path: str, as_assembly: bool = False) -> str:
    """Open an EXISTING document from disk (counterpart to open_new_part, which makes a BLANK doc).
    file_path: full path to the file.
      - Native .sldprt / .sldasm / .slddrw open directly.
      - Foreign .step / .iges / .x_t / NX .prt / .ipt / .CATPart import via a STAGED path: the
        CLASSIC translator (LoadFile4) first — proven for STEP/IGES and NX .prt — with a
        3D-Interconnect retry as the last resort. A clear OPEN_FAILED means no usable translator:
        convert to STEP or defer that file.
      - as_assembly=True (foreign files only): the file is an ASSEMBLY STEP — the classic import
        would flatten it to a MULTIBODY PART; this asks for a real assembly import instead.
    Makes the opened document active and bumps state_version."""
    params = {"file_path": file_path}
    if as_assembly:
        params["as_assembly"] = True
    return _call("open_document", params)


# ---------------------------------------------------------------------------
# Tool: create_sketch
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def create_sketch(
    plane: str = "",
    sketch_3d: bool = False,
    on_face: bool = False,
    face_index: int = -1,
    face_x: float = 0.0,
    face_y: float = 0.0,
    face_z: float = 0.0,
) -> str:
    """Create a new sketch on a plane OR on an existing model face.
    Default (on_face=False): provide plane (e.g. 'Front Plane', 'Top Plane', or a named ref plane like 'Plane1').
    On a model face (on_face=True), pick the face one of two ways:
      • face_index (PREFERRED) — the integer index of the target face from analyze_model(analysis_type='faces').
        Robust: it selects the face directly, so it works on a revolve end-cap / shaft end where a coordinate
        pick is ambiguous (the flat circular face's centre lies on the revolve axis → FACE_NOT_FOUND).
      • face_x/face_y/face_z — a point in METERS lying ON the target planar face (interior, NOT on an edge).
    Use on_face for features on existing geometry (recess/hub/keyway on a part face, a bore on a shaft end);
    plane names cannot reach model faces. face_index takes priority over face_x/y/z when >= 0.
    Curvex: sketch_3d=True opens a 3D SKETCH (no plane/face) — then add spline_3d / line_3d / point
    entities with x,y,z coordinates. face_index numbers solid faces first, then sheet (surface) faces,
    exactly as analyze_surface(mode='faces') lists them."""
    params = {"plane": plane, "on_face": on_face,
              "face_x": face_x, "face_y": face_y, "face_z": face_z}
    if sketch_3d:
        params = {"sketch_3d": True}
    if face_index >= 0:
        params["face_index"] = face_index
    return _call("create_sketch", params)


# ---------------------------------------------------------------------------
# Tool: add_sketch_entity
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def add_sketch_entity(
    entity_type: Literal["rectangle", "circle", "line", "arc", "arc_center", "ellipse", "spline", "fillet", "chamfer",
                         "spline_3d", "line_3d", "point"],
    x1: float = 0.0,
    y1: float = 0.0,
    x2: float = 0.0,
    y2: float = 0.0,
    z1: float = 0.0,
    z2: float = 0.0,
    xm: float = 0.0,
    ym: float = 0.0,
    cx: float = 0.0,
    cy: float = 0.0,
    radius: float = 0.0,
    vx: float = 0.0,
    vy: float = 0.0,
    distance: float = 0.0,
    direction: float = 0.0,
    points: str = "[]",
    construction: bool = False,
) -> str:
    """Add a sketch entity to the active sketch.
    entity_type='rectangle':  uses x1,y1 (first corner) and x2,y2 (opposite corner).
    entity_type='circle':     uses cx,cy (center) and radius.
    entity_type='line':       uses x1,y1 (start) and x2,y2 (end).
    entity_type='arc':        uses x1,y1 (start), x2,y2 (end), xm,ym (mid-arc point) — a 3-point arc.
    entity_type='arc_center': uses cx,cy (exact center), x1,y1 (start), x2,y2 (end) and optional
                              direction. PREFER this over 'arc' whenever the exact centre/radius are
                              known: it guarantees the radius, and the 3-point fit is unreliable on
                              shallow or near-collinear arcs.
    entity_type='ellipse':    uses cx,cy (center), x1,y1 (a point on the MAJOR axis), x2,y2 (a point
                              on the MINOR axis).
    entity_type='spline':     uses points — a JSON array STRING of flat through-points
                              '[x1,y1,x2,y2,...]' (>= 2 points), round-tripped exactly.
    entity_type='fillet':     uses vx,vy (vertex to round) and radius.
    entity_type='chamfer':    uses vx,vy (vertex to cut) and distance.
    Curvex (3D sketch, create_sketch(sketch_3d=True)):
    entity_type='spline_3d':  points = '[x1,y1,z1,x2,y2,z2,...]' (>= 2 points).
    entity_type='line_3d':    x1,y1,z1 -> x2,y2,z2.
    entity_type='point':      x1,y1(,z1) — also valid in 2D sketches.
    direction: only for 'arc_center' — sweep sense from start to end. OMIT IT (or pass 0) for the
               MINOR (<=180°) arc, which a corner round virtually always is; a wrong explicit sign
               SILENTLY draws the >180° complement. Pass +1 (CCW) or -1 (CW) only for a deliberate
               major sweep (a round-trip replays analyze's 'dir' verbatim).
    construction: True makes the entity CONSTRUCTION/reference geometry — it guides the profile but
               adds no edge. Mirrors analyze_model's per-segment 'construction' flag.

    This tool MIRRORS analyze_model 1:1 — every segment it emits (line, arc/circle, ellipse, spline,
    with cx/cy/x1/y1/x2/y2/radius/points/construction, and 'dir' on partial arcs) maps onto an
    entity_type here, so an analyzed sketch rebuilds without dropping or simplifying a curve.
    On COMPLETED the result carries result_geometry: what SolidWorks actually created, READ BACK
    rather than echoed — check the radius/endpoints against your intent before moving on.
    Rebuilding from exact coordinates: do NOT add coincident constraints between segments. Shared
    endpoint coordinates already close the profile, and a constraint that fails rolls the sketch back.
    All coordinates in METERS."""
    return _call(
        "add_sketch_entity",
        {
            "entity_type": entity_type,
            "x1": x1, "y1": y1, "x2": x2, "y2": y2,
            "z1": z1, "z2": z2,
            "xm": xm, "ym": ym,
            "cx": cx, "cy": cy, "radius": radius,
            "vx": vx, "vy": vy,
            "distance": distance,
            "direction": direction,
            "points": json.loads(points) if points else [],
            "construction": construction,
        },
    )


# ---------------------------------------------------------------------------
# Tool: add_sketch_entities (batch)
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def add_sketch_entities(segments: str) -> str:
    """Add MANY sketch entities to the active sketch in ONE call (the batch form of
    add_sketch_entity — prefer this whenever a profile has more than ~3 segments).
    segments: a JSON array STRING of entity records, each record = add_sketch_entity's
    parameters for one entity, e.g.
      '[{"entity_type":"line","x1":0,"y1":0,"x2":0.05,"y2":0},
        {"entity_type":"arc_center","cx":0.05,"cy":0.005,"x1":0.05,"y1":0,"x2":0.055,"y2":0.005},
        {"entity_type":"circle","cx":0.02,"cy":0.02,"radius":0.004,"construction":true}]'
    Corner rounds / fillet arcs: use arc_center WITHOUT "direction" — the tool then draws the
    MINOR (<=180°) arc deterministically (an explicit wrong sign silently draws the 270°
    complement); pass direction ±1 only for a deliberate major arc.
    Supported entity_type values and their parameters are IDENTICAL to add_sketch_entity
    (rectangle/circle/line/arc/arc_center/ellipse/spline/fillet/chamfer; per-record
    'construction': true supported; one difference: a 'spline' record's "points" is a plain
    JSON array [x1,y1,x2,y2,...], not a nested string). Segments are created in array order —
    list a profile's segments in contour order with EXACT shared endpoints (no coincident
    constraints needed).
    NOT transactional: on the first failing record the call returns FAILED naming segments[i]
    and how many earlier records were created — those remain in the sketch.
    On COMPLETED, result_geometry echoes {segment_count, counts per entity_type} (compact —
    NO per-segment geometry echo; read back with analyze_model(sketch, name=...) if needed).
    All coordinates in document units (meters)."""
    return _call("add_sketch_entities", {"segments": json.loads(segments) if segments else []})


# ---------------------------------------------------------------------------
# Tool: add_sketch_constraint
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def add_sketch_constraint(
    constraint_type: Literal[
        "horizontal", "vertical", "coincident", "parallel",
        "perpendicular", "tangent", "equal", "midpoint",
    ],
    px1: float,
    py1: float,
    px2: float = 0.0,
    py2: float = 0.0,
    entity_type1: Literal["SKETCHSEGMENT", "SKETCHPOINT"] = "SKETCHSEGMENT",
    entity_type2: Literal["SKETCHSEGMENT", "SKETCHPOINT"] = "SKETCHSEGMENT",
) -> str:
    """Apply a geometric constraint to sketch entities in the active sketch.
    constraint_type: 'horizontal', 'vertical' — single entity (px1, py1 only).
    constraint_type: 'coincident', 'parallel', 'perpendicular', 'tangent', 'equal', 'midpoint' — requires two entities (px2, py2).
    px1/py1: point on the first entity. px2/py2: point on the second entity (two-entity constraints).
    entity_type1/2: 'SKETCHSEGMENT' (default) or 'SKETCHPOINT' for point-based constraints like coincident/midpoint.
    All coordinates in document units (meters)."""
    return _call(
        "add_sketch_constraint",
        {
            "constraint_type": constraint_type,
            "px1": px1, "py1": py1,
            "px2": px2, "py2": py2,
            "entity_type1": entity_type1,
            "entity_type2": entity_type2,
        },
    )


# ---------------------------------------------------------------------------
# Tool: add_dimension
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def add_dimension(px: float, py: float, value: Annotated[float, Field(gt=0, description="Dimension value in METERS (e.g. 0.05 = 50mm)")], label_offset_x: float = 0.0, label_offset_y: float = -0.015) -> str:
    """Apply a smart dimension to the sketch segment nearest to point (px, py).
    px/py should be on or very near the target segment — e.g. the midpoint of a line.
    label_offset_x/y control where the dimension label is placed relative to the segment point.
    Works for any sketch geometry (rectangles, polygons, complex profiles)."""
    return _call(
        "add_dimension",
        {"px": px, "py": py, "value": value, "label_offset_x": label_offset_x,
            "label_offset_y": label_offset_y},
    )


# ---------------------------------------------------------------------------
# Tool: export_document
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def export_document(format: Literal["STEP", "IGES", "STL", "PDF", "DWG", "DXF"], file_path: str) -> str:
    """Export the active SolidWorks document to a file. The document remains open after export.
    format: 'STEP', 'IGES', 'STL', 'PDF', 'DWG', 'DXF'.
    file_path: full output path including filename and extension (e.g. 'C:/output/part.step').
    Note: DWG and DXF need a drawing document (Curvex has no drawing tools — export those from the original SolidPilot).
    PDF uses SolidWorks PDF export options. STEP/IGES/STL work with part or assembly documents.
    IGES must use a .igs extension (.iges is auto-corrected to .igs)."""
    # export does NOT change CAD state; the execution layer returns the same state_version.
    return _call("export_document", {"format": format, "file_path": file_path})


# ---------------------------------------------------------------------------
# Tool: verify_state
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def verify_state() -> str:
    """Read and return the current CAD state without modifying it."""
    return _call("verify_state", {})


# ---------------------------------------------------------------------------
# Tool: close_document
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def close_document(save: bool = False, close_all: bool = False) -> str:
    """Close the active SolidWorks document. Set save=True to save before closing.
    close_all=True closes ALL open documents (incl. invisibly-loaded component docs that a
    per-document close loop can never reach), DISCARDING unsaved changes — use to fully reset
    the document space between assembly jobs."""
    params = {"save": save}
    if close_all:
        params["close_all"] = True
    return _call("close_document", params)


# ---------------------------------------------------------------------------
# Tool: save_document
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def save_document(file_path: str = "") -> str:
    """Save the active SolidWorks document to disk.
    file_path: full output path including the document extension
    (.sldprt for parts, .sldasm for assemblies, .slddrw for drawings).
    If omitted, saves in place (only works if the document was saved before).
    A part must be saved to disk before it can be referenced by a drawing view."""
    return _call("save_document", {"file_path": file_path})


# ---------------------------------------------------------------------------
# Tool: analyze_model
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def analyze_model(
    analysis_type: Literal["mass_properties", "geometry", "bodies", "edges", "faces", "features", "sketch", "feature_map"],
    name: str = "",
    from_feature: str = "",
    to_feature: str = "",
    near: str = "",
    k: int = 0,
    axis: str = "",
) -> str:
    """Analyze the active SolidWorks part document (read-only, does NOT change state).
    analysis_type='mass_properties': returns volume, surface_area, center of gravity (cx, cy, cz) in document units.
    analysis_type='geometry': returns bodies, faces, edges, vertices counts of all solid bodies.
    analysis_type='bodies': PER-BODY fingerprints for multibody parts (e.g. a flattened assembly
        STEP import): volume, area, centroid, edge/vertex counts, and the body's face-index RANGE
        in the same enumeration 'faces' walks — segment the faces list per body with it.
    analysis_type='edges': returns a JSON object listing EVERY solid edge with its start/end/MIDPOINT 3D coords
        in meters (rounded to 6 decimals; closed/circular edges also report length) and a stable index `i`. Use
        the index `i` for add_edge_feature(edge_indices=...) — robust for crowded/concave edges — or a MIDPOINT
        for coordinate-based selection (e.g. edge_flange's ex/ey/ez). On a very large part (many hundreds of edges)
        this is the slowest mode; prefer 'features' for a general understanding. TARGETED (recommended when you
        already know roughly WHERE): pass near='[x,y,z]' (+ optional k, axis) to get only the k nearest edges to
        a point instead of the full dump — see near/k/axis below.
    analysis_type='faces': returns a JSON object listing EVERY solid face with a stable index `i`; planar faces
        also carry normal, area, and a representative on-plane point (meters, rounded to 6 decimals). Use the
        index `i` for create_sketch(on_face=True, face_index=i) — robust where a coordinate pick is ambiguous
        (e.g. a revolve end-cap / shaft end whose centre lies on the axis). TARGETED: pass near='[x,y,z]'
        (+ optional k, axis) for only the k nearest faces to a point — see near/k/axis below.
    analysis_type='features': the part's COMPACT RECIPE — this is the default "understand the part" read. Returns
        the ordered feature tree (name/type; suppressed shown only when true), each feature's driving dimensions
        (deduped, SI meters/radians, rounded to 6 decimals), a per-sketch SUMMARY (segment counts + an inline
        {cx,cy,r} for single-full-circle profiles), pattern semantics (instances / spacing_deg / distinct_instances
        / wraps), and equations / globals. Each sketch reports its plane as {ref, offset} where ref is the
        canonical English default plane ('Front Plane'/'Top Plane'/'Right Plane') and offset is the signed
        distance along its normal (offset 0 = that default plane itself; offset != 0 = a parallel face/plane
        at that height — sketch on the face there). Each extrude/cut reports extrude:{end (blind/through_all/
        ...), depth (blind only), reversed (present only when the direction is flipped)} so you know HOW it
        was built; for direction use the sketch's plane.offset (offset != 0 ⇒ a face, so a cut goes into the
        part). Features are listed in tree (history) ORDER — reproduce them in that exact order (order
        matters wherever features overlap). It does NOT dump every sketch segment's coordinates — that keeps the payload small
        and is enough to understand the part and build dimension/pattern variants. Use this first.
    analysis_type='sketch' (requires name=...): ONE sketch's FULL geometry — every segment's coordinates (rounded
        to 6 decimals) plus its plane. Use this only when you actually need exact sketch geometry (e.g. to reproduce
        an irregular profile); get the sketch name from the 'features' read first. name = the sketch feature name,
        e.g. 'Sketch2'.
    analysis_type='feature_map': per-feature geometry ATTRIBUTION — deterministically answers "which edges/faces
        did each feature act on?" (e.g. WHICH edge a fillet/chamfer was applied to — never guess an anchor). Walks
        the tree base→end with the rollback bar and diffs the topology between stops INSIDE the tool; returns one
        compact JSON {feature_count, map:[{feature, type, delta:{faces,edges,vertices}, consumed_edges:[{mid,len}],
        created_faces:[{point, normal?, planar, area}]}]} (6-decimal meters). consumed_edges = edges that existed
        BEFORE the feature and were consumed by it (both endpoints gone; merely trimmed neighbours excluded) — use
        a consumed edge's `mid` as the fillet/chamfer anchor `near` point (it references the PRE-feature geometry,
        exactly what the IR anchor needs). created_faces = genuinely new surfaces (trimmed existing planes excluded).
        Sketches/planes are listed without a delta; suppressed features are skipped. Optional from_feature/to_feature
        (tree names) limit the walk to a range. NON-DESTRUCTIVE: the rollback bar is restored to the end, nothing is
        saved — but it does rebuild the model feature-by-feature, so it is the slowest mode on big trees.

    near / k / axis (edges and faces modes ONLY — a TARGETED read instead of the full dump): when you already
        know approximately where the geometry is (the common build-time case — you almost always do), pass
        near='[x,y,z]' (a JSON string, meters) to return only the nearest entities to that point, each annotated
        with `dist` (meters) and still carrying its STABLE full-enumeration index `i` (so selection is unchanged).
        k (default 0 = no cap): keep only the k nearest. axis='[x,y,z]' (optional JSON string): keep only entities
        whose direction is ~parallel to axis — for faces that's the planar-face NORMAL (e.g. axis='[0,0,1]' → only
        faces on +Z planes), for edges the chord direction. The response adds total_edge_count/total_face_count so
        you know how many were filtered out. Omitting near preserves the exact historical full-dump behavior.
    Does NOT increment state_version."""
    return _call("analyze_model", {"analysis_type": analysis_type, "name": name,
                                   "from_feature": from_feature, "to_feature": to_feature,
                                   "near": near, "k": k, "axis": axis})


# ---------------------------------------------------------------------------
# Tool: get_selection
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def get_selection() -> str:
    """Report what the USER currently has selected in the SolidWorks GUI — the inverse of index-based selection.
    When the user clicks geometry in the SolidWorks window (e.g. while telling you what to do — "put a hole on
    THIS face"), call this to learn exactly which entity they mean. Each selected item is mapped to the SAME
    stable index analyze_model(faces/edges) reports, so you can act on it immediately:
      • a FACE  → {type:'face', i, planar, normal?, area, point?} → create_sketch(on_face=True, face_index=i)
      • an EDGE → {type:'edge', i, start, end, mid}              → add_edge_feature(edge_indices='[i]')
      • a VERTEX → {type:'vertex', point:[x,y,z]};  a reference PLANE → {type:'plane', name}
    Returns {selected_count, selection:[...]}. i = -1 if a selected face/edge couldn't be matched to a
    solid-body index. Read-only: does NOT change state_version and does NOT clear the selection — but call it
    BEFORE any tool that clears the selection (create_sketch, add_edge_feature, extrude cut, etc.), otherwise
    the user's pick is gone. If selected_count is 0, ask the user to click the face/edge they mean."""
    return _call("get_selection", {})


# ---------------------------------------------------------------------------
# Tool: edit_sketch
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def edit_sketch(sketch_name: str) -> str:
    """Reopen an existing sketch for editing. Counterpart to create_sketch.
    sketch_name: exact name of the sketch feature in the feature tree (e.g. 'Sketch1').
    Returns COMPLETED with ActiveSketch set to sketch_name.
    After editing, call any feature tool (create_surface, create_curve, ...) or create_sketch to exit the sketch."""
    return _call("edit_sketch", {"sketch_name": sketch_name})


# ---------------------------------------------------------------------------
# Tool: add_reference_geometry
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def add_reference_geometry(
    type: Literal["plane", "axis", "point", "plane_normal_to_curve", "plane_through_points"],
    ref_plane_name: str = "",
    offset: float = 0.0,
    entity1_name: str = "",
    entity1_type: str = "PLANE",
    entity2_name: str = "",
    entity2_type: str = "PLANE",
    px: float = 0.0,
    py: float = 0.0,
    pz: float = 0.0,
    refs: str = "",
) -> str:
    """Create reference geometry (plane, axis, or point) in the active part.
    type='plane': offset plane from ref_plane_name by offset (meters). E.g. ref_plane_name='Front Plane', offset=0.05.
    type='axis': axis at intersection of two entities. Provide entity1_name, entity1_type, entity2_name, entity2_type (e.g. 'Top Plane'/'PLANE' and 'Right Plane'/'PLANE').
    type='point': reference point at vertex (px, py, pz). Coordinates must match an existing vertex exactly.
    Curvex surface additions (refs = JSON array string of selection specs, see recipe://usage/surface):
    type='plane_normal_to_curve': refs='[<curve: sketch_segment/edge>, <point: vertex/sketch_point>]' — a
        plane perpendicular to the curve at that point (sweep profiles, cross-sections).
    type='plane_through_points': refs = three vertex / sketch_point specs.
    Returns the created feature name (e.g. 'Plane1', 'Axis1', 'Point1')."""
    return _call(
        "add_reference_geometry",
        {
            "type": type,
            "ref_plane_name": ref_plane_name,
            "offset": offset,
            "entity1_name": entity1_name,
            "entity1_type": entity1_type,
            "entity2_name": entity2_name,
            "entity2_type": entity2_type,
            "px": px, "py": py, "pz": pz,
            "refs": _json_list(refs, "refs"),
        },
    )


# ---------------------------------------------------------------------------
# Tool: modify_dimension
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def modify_dimension(
    name: str,
    value: float,
) -> str:
    """Change a named display dimension's value — the UNIVERSAL parametric edit (variant keystone).
    name: the dimension full-name exactly as analyze_model(features) reports it, e.g.
          'D1@Boss-Extrude1@Part.Part' or 'D1@Sketch1'.
    value: the new value in SI units — METERS for a length/distance, RADIANS for an angle
          (e.g. 0.036 = 36mm; 0.5236 = 30°). NOT mm/degrees.
    Workflow: analyze_model(analysis_type='features') → read a feature's dimension name + value (SI) →
          modify_dimension(name, new_value) → analyze again to confirm. Bumps state_version (geometry
          changes, unlike analyze). On COMPLETED the result carries result_geometry
          {dimension, requested, effective}: the value read back from SolidWorks AFTER rebuild — verify
          it matches your intent (an equation/relation may have driven it elsewhere). This is how you
          build variants (e.g. resize a boss, widen a slot, change a gear's tooth-spacing)."""
    return _call("modify_dimension", {"name": name, "value": value})


# ---------------------------------------------------------------------------
# Tool: edit_feature
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def edit_feature(
    feature_name: str,
    action: Literal["suppress", "unsuppress", "delete", "rename"],
    new_name: str = "",
) -> str:
    """Structurally edit an existing feature by name (suppress / unsuppress / delete / rename).
    feature_name: exact feature-tree name, e.g. 'Boss-Extrude1', 'Cut-Extrude1', 'CirPattern1'
          (get the names from analyze_model(analysis_type='features')).
    action='suppress':   removes the feature (and anything dependent on it) from the build WITHOUT deleting it.
    action='unsuppress': brings a suppressed feature back into the build.
    action='delete':     permanently removes the feature (works for ANY feature type, incl. sketches and reference geometry).
    action='rename':     renames the feature; requires new_name.
    new_name: required only for action='rename' (ignored otherwise).
    Bumps state_version. WARNING: suppress and delete CHANGE the model topology, so any coordinate /
    edge / face selection captured earlier may no longer resolve — re-run analyze_model
    (analysis_type='edges' or 'features') after a structural edit before selecting geometry again."""
    return _call(
        "edit_feature",
        {"feature_name": feature_name, "action": action, "new_name": new_name},
    )


# ---------------------------------------------------------------------------
# Tool: activate_document
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
def activate_document(title: str) -> str:
    """Switch the ACTIVE SolidWorks document to an already-open one by its title (e.g. 'gear' or
    'gear.SLDPRT'). Use this to read/compare another open part — e.g. activate the original, analyze_model
    it, then activate your copy — without OS window switching. Does NOT change geometry or state_version.
    The document must already be OPEN. Returns the now-active document title."""
    return _call("activate_document", {"title": title})




# ===========================================================================
# Curvex SURFACE TOOLS (new). Shared conventions — see recipe://usage/surface:
#   * units: METERS and RADIANS (same as every retained tool);
#   * selection lists are JSON array STRINGS of specs:
#       "Sketch2" | {"type":"sketch|feature|curve|surface|plane|axis","name":"..."}
#       {"type":"face|edge|body","index":n}   (global indices from analyze_surface)
#       {"type":"vertex","x":..,"y":..,"z":..} | {"type":"sketch_segment","name":"Spline1@3DSketch1"}
#       any spec may carry "mark" to override the tool's default selection mark;
#   * a write tool returns COMPLETED only when a new feature exists in the tree, its rebuild error
#     code is clean, and the tool's post-condition holds (e.g. a sheet body was added). Otherwise it
#     FAILS with the evidence — never success just because SolidWorks did not throw.
# ===========================================================================
_SPEC_HELP = ("JSON array string of selection specs (see recipe://usage/surface), e.g. "
              "'[{\"type\":\"sketch\",\"name\":\"Sketch1\"}]' or '[{\"type\":\"face\",\"index\":3}]'")


def _spec_doc(fn):
    """Expand {SPEC} in a tool docstring (a docstring must be a literal, so it is filled here)."""
    doc = (fn.__doc__ or "").replace("{SPEC}", _SPEC_HELP)
    if (fn.__name__.endswith("_surface") and fn.__name__ != "analyze_surface") or fn.__name__ in (
            "edit_face", "solid_feature", "solid_modify", "surface_to_solid", "body_ops"):
        doc += ("\n    On FAILED (feature not created, rebuild error, post-condition) the new feature is ROLLED BACK"
                " automatically, so the model stays as before the call.")
    fn.__doc__ = doc
    return fn


# ---------------------------------------------------------------------------
# Tool: analyze_surface  (read-only)
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def analyze_surface(
    mode: Literal["bodies", "faces", "edges", "health", "validate", "continuity", "deviation", "curvature",
                  "draft", "edge_curvature", "silhouette"] = "bodies",
    expect: Literal["any", "open", "closed", "solid"] = "any",
    body_index: int = -1,
    open_only: bool = False,
    max_items: Annotated[int, Field(ge=1, le=5000)] = 500,
    face_a: int = -1,
    face_b: int = -1,
    edge: int = -1,
    up_to: Literal["G0", "G1", "G2", "G3"] = "G2",
    g0_tol_mm: Annotated[float, Field(gt=0)] = 0.01,
    g1_tol_deg: Annotated[float, Field(gt=0)] = 0.1,
    g2_tol_pct: Annotated[float, Field(gt=0)] = 5.0,
    g3_tol_pct: Annotated[float, Field(gt=0)] = 10.0,
    search_radius_mm: Annotated[float, Field(gt=0)] = 0.5,
    from_faces: str = "",
    to_faces: str = "",
    spacing_mm: Annotated[float, Field(gt=0)] = 1.0,
    max_points: Annotated[int, Field(ge=100, le=10000)] = 2000,
    signed: bool = True,
    symmetric: bool = False,
    face: int = -1,
    grid: Annotated[int, Field(ge=5, le=30)] = 20,
    pull: str = "[0,1,0]",
    min_draft_deg: Annotated[float, Field(ge=0)] = 1.0,
    faces: str = "",
    samples: Annotated[int, Field(ge=10, le=400)] = 60,
    view: Literal["right", "front", "top"] = "right",
    reference_image: str = "",
    match_iou: Annotated[float, Field(gt=0, le=1)] = 0.90,
    max_dev_pct: Annotated[float, Field(gt=0)] = 2.0,
    stations: Annotated[int, Field(ge=5, le=50)] = 20,
    allow_mirror: bool = True,
) -> str:
    """READ-ONLY surface reader and quality analysis (solid AND sheet bodies). Never changes the model
    or state_version. Global indices: solid bodies first (same order as analyze_model), then sheet bodies.
    mode='bodies': every body (kind solid|sheet, faces, edges, open edges, Check3 faults, classification).
        Also acknowledges a VERIFICATION_REQUIRED latch after a contention.
    mode='faces' / 'edges': indexed faces (surface type, area, UV bounds, open edges) / edges (open?,
        adjacent face indices, length, tolerance). Filter with body_index; edges: open_only=True lists
        only boundary edges. Use these indices in every surface tool's selection specs.
    mode='health': feature-tree rebuild errors/warnings/suppression + GetWhatsWrong.
    mode='validate': SIX separate properties — feature health, geometric validity (Check3), boundary
        state (open edges/loops), closure, watertightness, connectivity — and per-body classification
        Invalid | Valid open | Valid disconnected | Valid closed sheet | Watertight solid. 'verified' =
        valid AND matches expect (any|open|closed|solid). An open surface is VALID. Also clears the latch.
    mode='continuity': G0..G3 across the shared boundary of face_a/face_b (optional edge), gated in
        order up_to; tolerances g0_tol_mm 0.01, g1_tol_deg 0.1, g2_tol_pct 5, g3_tol_pct 10 (G3 is an
        estimate). Sampled ~1/mm, 16..200 per edge.
    mode='deviation': surface-to-surface distance from_faces -> to_faces (JSON lists of face indices or
        {"type":"body","index":n}); trimmed UV grid at spacing_mm (>=10x10, <= max_points), overhang
        excluded, worst 5 refined; max/min/mean/RMS/P95 in mm; signed; symmetric adds b->a + Hausdorff.
    mode='curvature': principal curvature / min radius on `face` over a grid x grid UV sample.
    mode='draft': moldability — per face (faces '[i,j]' or body_index, default all) min/max draft angle
        against the `pull` direction '[x,y,z]', classified positive | negative | requires_draft |
        straddle with min_draft_deg (like SOLIDWORKS Draft Analysis).
    mode='edge_curvature': the numbers behind a curvature comb on `edge`: curvature / radius samples,
        min radius, inflection count and the largest curvature step (a jump = not G2 inside a curve).
    mode='silhouette': does the model LOOK like the reference? Outline of the visible bodies in `view`
        (right = side, front, top) vs `reference_image` (png/jpg/bmp path on this PC, plain background
        best): iou, aspect/height error, the worst top/bottom edge deviations in mm with their station
        along the length (positive = model edge higher), match.verified (iou >= match_iou and max dev <=
        max_dev_pct of the length), reliable flag, and an overlay PNG path (green both / red model only /
        blue reference only) for a visual check only when the numbers are not enough. Without
        reference_image: outline size only. See get_recipe('reference').
    Every numeric result states its method and a 'reliable' flag. SolidWorks has no numeric API for
    zebra/curvature/deviation displays — these are computed values, not screenshots of those tools."""
    p = {"mode": mode}
    if mode == "bodies":
        pass
    elif mode in ("faces", "edges"):
        p.update(body_index=body_index, max_items=max_items)
        if mode == "edges":
            p["open_only"] = open_only
    elif mode == "validate":
        p["expect"] = expect
    elif mode == "continuity":
        p.update(face_a=face_a, face_b=face_b, edge=edge, up_to=up_to, g0_tol_mm=g0_tol_mm,
                 g1_tol_deg=g1_tol_deg, g2_tol_pct=g2_tol_pct, g3_tol_pct=g3_tol_pct,
                 search_radius_mm=search_radius_mm)
    elif mode == "deviation":
        p.update({"from": _json_list(from_faces, "from_faces"), "to": _json_list(to_faces, "to_faces"),
                  "spacing_mm": spacing_mm, "max_points": max_points, "signed": signed, "symmetric": symmetric})
    elif mode == "curvature":
        p.update(face=face, grid=grid)
    elif mode == "draft":
        p.update(pull=_json_list(pull, "pull"), min_draft_deg=min_draft_deg, body_index=body_index,
                 faces=_json_list(faces, "faces"), grid=min(grid, 30))
    elif mode == "edge_curvature":
        p.update(edge=edge, samples=samples)
    elif mode == "silhouette":
        p.update(view=view, reference_image=reference_image or None, match_iou=match_iou,
                 max_dev_pct=max_dev_pct, stations=stations, allow_mirror=allow_mirror, body_index=body_index)
    return _call("analyze_surface", _clean(p))


# ---------------------------------------------------------------------------
# Tool: create_curve
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def create_curve(
    type: Literal["spline_3d", "equation_spline_3d", "xyz_points", "projected", "composite", "helix", "intersection"],
    points: str = "",
    closed: bool = False,
    natural_ends: bool = False,
    x_expression: str = "",
    y_expression: str = "",
    z_expression: str = "",
    t_start: str = "0",
    t_end: str = "1",
    sketch: str = "",
    onto: str = "",
    reverse: bool = False,
    segments: str = "",
    entities: str = "",
    defined_by: Literal["height_and_pitch", "pitch_and_revolution", "height_and_revolution", "spiral"] = "height_and_pitch",
    height: float = 0.0,
    pitch: float = 0.0,
    revolutions: float = 0.0,
    taper_angle: float = 0.0,
    start_angle: float = 0.0,
    clockwise: bool = False,
) -> str:
    """Create a 3D curve (the curve engine for surface work). Meters / radians.
    type='spline_3d': a new 3D sketch holding one through-point spline; points = JSON '[x1,y1,z1,x2,y2,z2,...]'
        (>= 2 points), closed=True appends the first point. Result details give segment_ref
        ('Spline1@3DSketch1') for use as sweep path / boundary curve.
    type='equation_spline_3d': x_expression/y_expression/z_expression in parameter t over t_start..t_end
        (strings, e.g. '0.05*cos(t)'), in a new 3D sketch.
    type='xyz_points': Curve-Through-XYZ-Points feature from points.
    type='projected': project `sketch` onto `onto` (faces, or a second sketch for sketch-on-sketch).
    type='composite': join connected `segments` (edges / sketch segments / curves) into one curve.
    type='helix': from `sketch` with one circle; defined_by + height/pitch/revolutions, optional taper.
    type='intersection': intersection curves of `entities` (faces/planes/surfaces) into a new 3D sketch.
    Selection params (onto, segments, entities) take a {SPEC}.
    COMPLETED only when the new curve/sketch feature exists and rebuilds cleanly."""
    p = {"type": type}
    if type in ("spline_3d", "xyz_points"):
        p.update(points=_json_list(points, "points"), closed=closed, natural_ends=natural_ends)
    elif type == "equation_spline_3d":
        p.update(x_expression=x_expression, y_expression=y_expression, z_expression=z_expression,
                 t_start=t_start, t_end=t_end)
    elif type == "projected":
        p.update(sketch=sketch, onto=_json_list(onto, "onto"), reverse=reverse)
    elif type == "composite":
        p["segments"] = _json_list(segments, "segments")
    elif type == "helix":
        p.update(sketch=sketch, defined_by=defined_by, height=height, pitch=pitch, revolutions=revolutions,
                 taper_angle=taper_angle, start_angle=start_angle, clockwise=clockwise, reverse=reverse)
    elif type == "intersection":
        p["entities"] = _json_list(entities, "entities")
    return _call("create_curve", _clean(p))


# ---------------------------------------------------------------------------
# Tool: modify_spline
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def modify_spline(sketch: str, segment: str, actions: str = '[{"action":"inspect"}]', continue_on_error: bool = False) -> str:
    """Edit (or inspect) an existing spline in a 2D or 3D sketch: sketch='3DSketch1', segment='Spline1'.
    actions: JSON array string, applied in order, e.g.
      '[{"action":"set_tangency","index":0,"radial_deg":90,"polar_deg":0,"magnitude":1.2},
        {"action":"set_curvature","index":2,"radius":0.04},
        {"action":"move_point","index":1,"x":0.02,"y":0.01,"z":0.0}]'
    Actions: inspect | move_point{index,x,y,z} | move_control_point{index,x,y,z} | insert_point{x,y,z} |
    delete_point{index} | set_tangency{index,radial_deg?,polar_deg?,magnitude?,side?} |
    set_curvature{index,radius|curvature} | reset_handle{index} | add_tangency_control{x,y,z} |
    add_curvature_control{x,y,z} | relax | simplify{tolerance} | proportional{value} | set_weights{weights}.
    Index = spline point number (0-based). Stops at the first failing action unless continue_on_error.
    Returns the spline state after editing (points, handles, degree, length) and the sketch's health."""
    return _call("modify_spline", {"sketch": sketch, "segment": segment,
                                   "actions": _json_list(actions, "actions") or [],
                                   "continue_on_error": continue_on_error})


# ---------------------------------------------------------------------------
# Tool: create_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def create_surface(
    type: Literal["planar", "extruded", "revolved", "offset", "ruled", "mid_surface"],
    sketch: str = "",
    boundary: str = "",
    depth: float = 0.0,
    depth2: float = 0.0,
    end_condition: Literal["blind", "mid_plane", "through_all"] = "blind",
    reverse: bool = False,
    draft_angle: float = 0.0,
    draft_outward: bool = False,
    cap_ends: bool = False,
    axis: str = "",
    angle: float = 6.283185307179586,
    angle2: float = 0.0,
    revolve_type: Literal["one_direction", "mid_plane", "two_direction"] = "one_direction",
    faces: str = "",
    distance: float = 0.0,
    edges: str = "",
    ruled_type: Literal["normal", "tangent", "tapered_to_vector", "perpendicular_to_vector", "sweep"] = "normal",
    vector: str = "",
    flip_dir: bool = False,
    trim_and_sew: bool = False,
    alternate_face: bool = False,
    placement: Annotated[float, Field(ge=0, le=1)] = 0.5,
    knit: bool = True,
) -> str:
    """Create a surface (sheet) body. Meters / radians. COMPLETED requires a new feature AND +1 sheet body.
    type='planar': from a closed planar `sketch` or `boundary` edges.
    type='extruded': `sketch` profile (open or closed) by depth (depth2 > 0 = second direction),
        end_condition blind|mid_plane|through_all, optional draft_angle, cap_ends.
    type='revolved': `sketch` around its centerline (or `axis` spec), angle (default 2*pi), revolve_type.
    type='offset': offset `faces` by distance (negative = reverse side; 0 = copy surface).
    type='ruled': from `edges` by distance, ruled_type, optional `vector` '[dx,dy,dz]'. The edges are
        selected with mark 4 (default adjacent face) or mark 6 when alternate_face=True (API remarks).
    type='mid_surface': from opposing `faces` pairs of one solid, placement 0..1, knit.
    Selection params (boundary, axis, faces, edges) take a {SPEC}."""
    p = {"type": type}
    if type in ("planar", "extruded", "revolved"):
        p["sketch"] = sketch or None
    if type == "planar":
        p["boundary"] = _json_list(boundary, "boundary")
    elif type == "extruded":
        p.update(depth=depth, depth2=depth2, end_condition=end_condition, reverse=reverse,
                 draft_angle=draft_angle, draft_outward=draft_outward, cap_ends=cap_ends)
    elif type == "revolved":
        p.update(axis=_json_list(axis, "axis"), angle=angle, angle2=angle2, revolve_type=revolve_type, reverse=reverse)
    elif type == "offset":
        p.update(faces=_json_list(faces, "faces"), distance=distance)
    elif type == "ruled":
        p.update(edges=_json_list(edges, "edges"), distance=distance, ruled_type=ruled_type,
                 vector=_json_list(vector, "vector"), flip_dir=flip_dir, trim_and_sew=trim_and_sew, angle=angle2,
                 alternate_face=alternate_face)
    elif type == "mid_surface":
        p.update(faces=_json_list(faces, "faces"), placement=placement, knit=knit)
    return _call("create_surface", _clean(p))


# ---------------------------------------------------------------------------
# Tool: sweep_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def sweep_surface(
    path: str,
    profile: str = "",
    guides: str = "",
    circular_profile: bool = False,
    circular_diameter: float = 0.0,
    twist_control: int = 0,
    twist_angle: float = 0.0,
    start_tangency: int = 0,
    end_tangency: int = 0,
    path_align: int = 0,
    merge_smooth_faces: bool = True,
    keep_tangency: bool = False,
) -> str:
    """Swept surface: `profile` (selection mark 1) along `path` (mark 4), optional `guides` (mark 2).
    path/profile/guides take a {SPEC}; a 3D-sketch spline path is
    '[{"type":"sketch_segment","name":"Spline1@3DSketch1"}]' or the whole sketch by name.
    circular_profile=True sweeps a circle of circular_diameter (no profile sketch needed).
    twist_control / start_tangency / end_tangency / path_align are the SolidWorks enum ints (0 = default:
    follow path, no tangency). COMPLETED requires a new feature and +1 sheet body."""
    return _call("sweep_surface", _clean({
        "path": _json_list(path, "path"), "profile": _json_list(profile, "profile"),
        "guides": _json_list(guides, "guides"), "circular_profile": circular_profile,
        "circular_diameter": circular_diameter, "twist_control": twist_control, "twist_angle": twist_angle,
        "start_tangency": start_tangency, "end_tangency": end_tangency, "path_align": path_align,
        "merge_smooth_faces": merge_smooth_faces, "keep_tangency": keep_tangency}))


# ---------------------------------------------------------------------------
# Tool: loft_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def loft_surface(
    profiles: str,
    guides: str = "",
    closed: bool = False,
    start_tangency: int = 0,
    end_tangency: int = 0,
    force_non_rational: bool = False,
) -> str:
    """Lofted surface through >= 2 `profiles` (IN ORDER, selection mark 1) with optional `guides`
    (mark 2). profiles/guides take a {SPEC}. Profiles may be open or closed
    sketches, curves or edges. start/end_tangency are the SolidWorks enum ints (0 = none).
    Loft connectors have no SolidWorks API: control twist by profile point order instead.
    COMPLETED requires a new feature and +1 sheet body."""
    return _call("loft_surface", _clean({
        "profiles": _json_list(profiles, "profiles"), "guides": _json_list(guides, "guides"),
        "closed": closed, "start_tangency": start_tangency, "end_tangency": end_tangency,
        "force_non_rational": force_non_rational}))


# ---------------------------------------------------------------------------
# Tool: boundary_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def boundary_surface(direction1: str, direction2: str = "", curve_tangency: str = "", force_non_rational: bool = False) -> str:
    """Boundary surface from curves in direction 1 (selection mark 8193) and optional direction 2
    (mark 16385), as in the official API example. direction1/direction2 take a {SPEC}; give ONE spec per
    curve (sketch_segment or a single-contour sketch). One direction needs >= 2 curves.
    curve_tangency: optional JSON '[{"direction":1,"index":0,"tangent_type":0,"draft_angle":0,"tangent_length":1}]'
    (tangent_type = SolidWorks enum int). Curve and direction data are set for EVERY curve before the
    feature (SetNetBlendCurveData / SetNetBlendDirectionData), which the API requires.
    COMPLETED requires a new feature and +1 sheet body."""
    return _call("boundary_surface", _clean({
        "direction1": _json_list(direction1, "direction1"), "direction2": _json_list(direction2, "direction2"),
        "curve_tangency": _json_list(curve_tangency, "curve_tangency"), "force_non_rational": force_non_rational}))


# ---------------------------------------------------------------------------
# Tool: fill_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def fill_surface(
    boundary: str,
    constraint_curves: str = "",
    curvature_control: Literal["contact", "tangent", "curvature"] = "contact",
    curvature_control_per_edge: str = "",
    resolution: Annotated[int, Field(ge=1, le=3)] = 3,
    merge_result: bool = False,
    optimize: bool = False,
    direction_faces: str = "",
    tangent_tol_deg: Annotated[float, Field(gt=0, le=10)] = 0.1,
    accept_deg: Annotated[float, Field(gt=0, le=10)] = 1.0,
) -> str:
    """Filled surface (patch) inside a closed `boundary` loop (edges / sketch segments), with optional
    `constraint_curves`. Selection params take a {SPEC}.
    curvature_control applies to every boundary (contact | tangent | curvature to the face the patch
    blends into); curvature_control_per_edge '["tangent","contact",...]' overrides per boundary.
    Tangent / curvature: each such boundary must be a MODEL edge; the face to blend into defaults to
    the edge's adjacent face, or give direction_faces '[{"type":"face","index":n}, ...]' (one per
    boundary, same order). The tool tries the documented routes in order (boundary arrays + direction
    faces; contact then IFillSurfaceFeatureData.SetCurvatureControl; selection marks) and keeps the first
    patch whose measured angle to its direction faces along the boundary is <= tangent_tol_deg (target,
    default 0.1 = the continuity G1 tolerance). If none reaches it but the best is <= accept_deg, that
    route is rebuilt and kept with details.below_target=true. Otherwise CONTINUITY_NOT_REACHED, rolled
    back. Runtime 18.11.2026: curvature -> G2 (0.016 deg); tangent -> 0.34 deg (below the 0.1 target).
    Sketch boundaries must be contact (SolidWorks rule). Confirm with analyze_surface(mode='continuity').
    COMPLETED requires a new feature and (unless merge_result) +1 sheet body."""
    return _call("fill_surface", _clean({
        "boundary": _json_list(boundary, "boundary"), "constraint_curves": _json_list(constraint_curves, "constraint_curves"),
        "curvature_control": curvature_control,
        "curvature_control_per_edge": _json_list(curvature_control_per_edge, "curvature_control_per_edge"),
        "direction_faces": _json_list(direction_faces, "direction_faces"), "tangent_tol_deg": tangent_tol_deg, "accept_deg": accept_deg,
        "resolution": resolution, "merge_result": merge_result, "optimize": optimize}))


# ---------------------------------------------------------------------------
# Tool: trim_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def trim_surface(
    trim_tools: str,
    pieces: str,
    mode: Literal["standard", "mutual"] = "standard",
    pick_action: Literal["keep", "remove"] = "keep",
    knit_result: bool = False,
) -> str:
    """Trim surfaces. mode='standard': `trim_tools` (plane / surface / sketch) cut the surfaces they
    cross; mode='mutual': `trim_tools` are the surfaces trimming each other. Selection params take a
    {SPEC}.
    pieces: JSON '[{"x":..,"y":..,"z":..}]' — points (meters) lying ON the regions to keep (or to
    remove when pick_action='remove'), picked after the trim preview; or '[{"face":n,"x":..,"y":..,"z":..}]'
    to snap the point onto face n (x/y/z optional: without them the face's box centre is snapped).
    Give a SURFACE trim tool as its feature ('{"type":"feature","name":"Surface-Extrude2"}') or body spec
    (verified 17.11.2026). The tool tries several documented pick routes and keeps the first whose
    feature really changes the surface area (details.route / details.attempts).
    COMPLETED requires a new feature and a changed topology or surface area."""
    return _call("trim_surface", _clean({
        "trim_tools": _json_list(trim_tools, "trim_tools"), "pieces": _json_list(pieces, "pieces"),
        "mode": mode, "pick_action": pick_action, "knit_result": knit_result}))


# ---------------------------------------------------------------------------
# Tool: extend_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def extend_surface(
    targets: str,
    distance: float = 0.0,
    end_condition: Literal["distance", "up_to_point", "up_to_surface"] = "distance",
    up_to: str = "",
    extension_type: Literal["same_surface", "linear"] = "same_surface",
) -> str:
    """Extend a surface across open `targets` (boundary edges or a face) by distance (meters), or
    up_to a point / surface. extension_type: same_surface (follows curvature) | linear (tangent).
    Selection params take a {SPEC}. COMPLETED requires a new, healthy feature."""
    return _call("extend_surface", _clean({
        "targets": _json_list(targets, "targets"), "distance": distance, "end_condition": end_condition,
        "up_to": _json_list(up_to, "up_to"), "extension_type": extension_type}))


# ---------------------------------------------------------------------------
# Tool: untrim_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def untrim_surface(
    targets: str,
    face_untrim: Literal["all_edges", "internal_edges", "external_edges"] = "all_edges",
    edge_untrim: Literal["extend", "connect"] = "extend",
    distance: float = 0.15,
    merge: bool = True,
) -> str:
    """Untrim a surface: restore a face to its natural boundary (face target; face_untrim all/internal/
    external edges) or extend chosen edges (edge targets; edge_untrim extend edges | connect endpoints).
    distance = extension of the natural boundary as a FRACTION (UI percent / 100, default 0.15).
    Enum values are resolved from the installed swconst. Selection takes a {SPEC}.
    COMPLETED requires a new, healthy feature."""
    return _call("untrim_surface", _clean({
        "targets": _json_list(targets, "targets"), "face_untrim": face_untrim, "edge_untrim": edge_untrim,
        "distance": distance, "merge": merge}))


# ---------------------------------------------------------------------------
# Tool: knit_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def knit_surface(
    surfaces: str,
    tolerance: Annotated[float, Field(ge=1e-7, le=1e-4)] = 0.0000025,
    try_form_solid: bool = False,
    require_solid: bool = True,
    solid_fallback: bool = True,
    merge_entities: bool = True,
    gap_max: float = 0.0,
) -> str:
    """Knit surfaces (sheet bodies / faces, selection mark 1) into one body. tolerance in METERS
    (1e-7..1e-4 = 0.0001..0.1 mm; default 0.0025 mm). try_form_solid=True asks SolidWorks to close a
    watertight set into a solid; if SolidWorks only produces a closed sheet, solid_fallback=True adds a
    Thicken (fill volume) feature to form the solid (reported in details). With try_form_solid,
    require_solid=True (default) makes the call FAIL unless a solid body appeared.
    Selection takes a {SPEC}. Check the outcome with analyze_surface(mode='validate').
    COMPLETED requires a new, healthy feature."""
    return _call("knit_surface", _clean({
        "surfaces": _json_list(surfaces, "surfaces"), "tolerance": tolerance, "try_form_solid": try_form_solid,
        "require_solid": require_solid, "solid_fallback": solid_fallback,
        "merge_entities": merge_entities, "gap_max": gap_max}))


# ---------------------------------------------------------------------------
# Tool: edit_face
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def edit_face(
    operation: Literal["delete", "delete_patch", "delete_fill", "replace", "move_offset", "move_translate", "intersect"],
    faces: str = "",
    replacement: str = "",
    distance: float = 0.0,
    vector: str = "",
    bodies: str = "",
    merge: bool = True,
    consume_surfaces: bool = False,
) -> str:
    """Direct face edits. delete | delete_patch | delete_fill: remove `faces` (patch/fill the hole).
    replace: replace target `faces` (mark 1) with a `replacement` surface (mark 2).
    move_offset: offset `faces` by distance; move_translate: translate `faces` by vector '[dx,dy,dz]'.
    intersect: build a solid from the region enclosed by `bodies` (surfaces/planes/solids); merge,
    consume_surfaces. Selection params take a {SPEC}.
    COMPLETED requires a new, healthy feature (delete: changed topology)."""
    return _call("edit_face", _clean({
        "operation": operation, "faces": _json_list(faces, "faces"),
        "replacement": _json_list(replacement, "replacement"), "distance": distance,
        "vector": _json_list(vector, "vector"), "bodies": _json_list(bodies, "bodies"),
        "merge": merge, "consume_surfaces": consume_surfaces}))


# ---------------------------------------------------------------------------
# Tool: fillet_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def fillet_surface(
    radius: Annotated[float, Field(gt=0, description="Fillet radius in METERS")],
    mode: Literal["face", "edge"] = "face",
    face_set1: str = "",
    face_set2: str = "",
    edges: str = "",
    propagate: bool = True,
) -> str:
    """Fillet surfaces. mode='face': face fillet between face_set1 (mark 2) and face_set2 (mark 4) —
    the classic way to blend two surface bodies; mode='edge': constant-radius fillet on `edges` of a
    surface body. Selection params take a {SPEC}.
    COMPLETED requires a new, healthy feature and changed topology."""
    return _call("fillet_surface", _clean({
        "radius": radius, "mode": mode, "face_set1": _json_list(face_set1, "face_set1"),
        "face_set2": _json_list(face_set2, "face_set2"), "edges": _json_list(edges, "edges"), "propagate": propagate}))


# ---------------------------------------------------------------------------
# Tool: split_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def split_surface(
    faces: str,
    mode: Literal["project", "intersect"] = "project",
    sketch: str = "",
    tools: str = "",
    single_direction: bool = False,
    reverse: bool = False,
) -> str:
    """Split faces with a split line. mode='project': project `sketch` (mark 4) onto `faces` (mark 1);
    mode='intersect': split `faces` where `tools` (planes / surfaces) cross them.
    Selection params take a {SPEC}. Splitting creates face boundaries for later trims,
    fills and face fillets. COMPLETED requires a new feature and changed topology."""
    return _call("split_surface", _clean({
        "faces": _json_list(faces, "faces"), "mode": mode, "sketch": sketch or None,
        "tools": _json_list(tools, "tools"), "single_direction": single_direction, "reverse": reverse}))


# ---------------------------------------------------------------------------
# Tool: thicken_surface
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def thicken_surface(
    surface: str,
    thickness: float = 0.0,
    direction: Literal["side1", "side2", "both"] = "side1",
    fill_volume: bool = False,
    merge: bool = True,
) -> str:
    """Thicken a surface into a solid by thickness (meters), side1|side2|both; fill_volume=True turns a
    CLOSED surface body into a solid (thickness ignored). COMPLETED requires a new, healthy feature and
    a NEW solid body when there was no solid to merge into (or merge=False), otherwise changed topology.
    Selection takes a {SPEC} (selected with mark 1, as the API requires). Confirm with analyze_surface(mode='validate', expect='solid')."""
    return _call("thicken_surface", _clean({
        "surface": _json_list(surface, "surface"), "thickness": thickness, "direction": direction,
        "fill_volume": fill_volume, "merge": merge}))



# ---------------------------------------------------------------------------
# Hybrid modeling (solid + surface) — Curvex must stand alone: surface work on real products
# ends in a solid, so the solid operations surface work needs live here too.
# ---------------------------------------------------------------------------
@mcp.tool(structured_output=False)
@_spec_doc
def solid_feature(
    type: Literal["extrude", "cut", "revolve", "revolve_cut", "sweep", "sweep_cut", "loft"],
    sketch: str = "",
    depth: Annotated[float, Field(ge=0)] = 0.0,
    depth2: Annotated[float, Field(ge=0)] = 0.0,
    end_condition: Literal["blind", "through_all", "through_all_both", "mid_plane", "up_to_next",
                           "up_to_surface", "offset_from_surface", "up_to_body", "up_to_vertex"] = "blind",
    end_condition2: str = "",
    up_to: str = "",
    offset: float = 0.0,
    offset_reverse: bool = False,
    start_offset: float = 0.0,
    direction: str = "",
    reverse: bool = False,
    flip_side: bool = False,
    draft_angle: float = 0.0,
    draft_outward: bool = False,
    merge: bool = True,
    bodies: str = "",
    axis: str = "",
    angle: float = 6.283185307179586,
    angle2: float = 0.0,
    revolve_type: Literal["one_direction", "mid_plane", "two_direction"] = "one_direction",
    profile: str = "",
    path: str = "",
    guides: str = "",
    profiles: str = "",
    circular_profile: bool = False,
    circular_diameter: float = 0.0,
    closed: bool = False,
    start_tangency: int = 0,
    end_tangency: int = 0,
) -> str:
    """Solid feature for HYBRID surface work (meters / radians). COMPLETED requires a new healthy
    feature and +1 solid body (first solid / merge=False) or changed topology (cut, merged boss).
    type='extrude' | 'cut': closed `sketch` (name or {SPEC}); end_condition blind | through_all |
        through_all_both | mid_plane | up_to_next | up_to_surface | offset_from_surface (offset) |
        up_to_body | up_to_vertex — the last four need `up_to` (face, sheet body, plane or vertex spec;
        a SURFACE body is the classic hybrid move: extrude a solid up to a freeform surface).
        depth2 / end_condition2 = second direction; start_offset; draft_angle (rad); `direction` spec;
        cut: flip_side keeps the outside. `bodies` limits the feature to those bodies.
    type='revolve' | 'revolve_cut': `sketch` with a centerline (or `axis` spec), angle / angle2,
        revolve_type.
    type='sweep' | 'sweep_cut': `profile` + `path` (+ `guides`), or circular_profile + circular_diameter.
    type='loft': `profiles` (>= 2, in order) + optional `guides`; start/end_tangency enum ints."""
    p = {"type": type, "merge": merge, "reverse": reverse}
    if type in ("extrude", "cut"):
        p.update(sketch=_json_list(sketch, "sketch") if sketch.strip().startswith(("[", "{")) else sketch,
                 depth=depth, depth2=depth2, end_condition=end_condition, end_condition2=end_condition2 or None,
                 up_to=_json_list(up_to, "up_to"), offset=offset, offset_reverse=offset_reverse,
                 start_offset=start_offset, direction=_json_list(direction, "direction"), flip_side=flip_side,
                 draft_angle=draft_angle, draft_outward=draft_outward, bodies=_json_list(bodies, "bodies"))
    elif type in ("revolve", "revolve_cut"):
        p.update(sketch=_json_list(sketch, "sketch") if sketch.strip().startswith(("[", "{")) else sketch,
                 axis=_json_list(axis, "axis"), angle=angle, angle2=angle2, revolve_type=revolve_type,
                 bodies=_json_list(bodies, "bodies"))
    elif type in ("sweep", "sweep_cut"):
        p.update(profile=_json_list(profile, "profile") if profile.strip().startswith(("[", "{")) else (profile or None),
                 path=_json_list(path, "path") if path.strip().startswith(("[", "{")) else (path or None),
                 guides=_json_list(guides, "guides"), circular_profile=circular_profile,
                 circular_diameter=circular_diameter, start_tangency=start_tangency, end_tangency=end_tangency)
    else:
        p.update(profiles=_json_list(profiles, "profiles"), guides=_json_list(guides, "guides"), closed=closed,
                 start_tangency=start_tangency, end_tangency=end_tangency)
    return _call("solid_feature", _clean(p))


@mcp.tool(structured_output=False)
@_spec_doc
def solid_modify(
    operation: Literal["shell", "draft", "fillet", "chamfer"],
    thickness: Annotated[float, Field(ge=0)] = 0.0,
    outward: bool = False,
    faces: str = "",
    bodies: str = "",
    neutral: str = "",
    angle: float = 0.0,
    flip: bool = False,
    propagate_tangent: bool = True,
    edges: str = "",
    radius: Annotated[float, Field(ge=0)] = 0.0,
    profile: Literal["circular", "curvature_continuous"] = "circular",
    propagate: bool = True,
    distance: Annotated[float, Field(ge=0)] = 0.0,
    distance2: Annotated[float, Field(ge=0)] = 0.0,
) -> str:
    """Modify a solid (meters / radians). Selection params take a {SPEC}.
    shell: thickness, `faces` to remove (open faces; none = closed hollow of `bodies`), outward.
    draft: `neutral` plane/face + `faces` to draft, angle (RADIANS), flip, propagate_tangent.
    fillet: `edges` (or `faces`) by radius; profile='curvature_continuous' gives a G2 (curvature-
        continuous) fillet — the surfacing choice where highlights must flow; 'circular' is G1.
    chamfer: `edges`, distance (+ angle, or distance2 for distance-distance).
    Check the result with analyze_surface(mode='validate', expect='solid')."""
    p = {"operation": operation}
    if operation == "shell":
        p.update(thickness=thickness, outward=outward, faces=_json_list(faces, "faces"), bodies=_json_list(bodies, "bodies"))
    elif operation == "draft":
        p.update(neutral=_json_list(neutral, "neutral"), faces=_json_list(faces, "faces"), angle=angle, flip=flip,
                 propagate_tangent=propagate_tangent)
    elif operation == "fillet":
        p.update(edges=_json_list(edges, "edges"), faces=_json_list(faces, "faces"), radius=radius, profile=profile,
                 propagate=propagate)
    else:
        p.update(edges=_json_list(edges, "edges"), distance=distance, distance2=distance2,
                 angle=angle if angle > 0 else None)
    return _call("solid_modify", _clean(p))


@mcp.tool(structured_output=False)
@_spec_doc
def surface_to_solid(
    operation: Literal["cut_with_surface", "knit_solid", "thicken_fill", "intersect"],
    surface: str = "",
    surfaces: str = "",
    bodies: str = "",
    flip: bool = False,
    keep_piece_index: int = 0,
    tolerance: Annotated[float, Field(ge=1e-7, le=1e-4)] = 2.5e-6,
    merge: bool = True,
    consume_surfaces: bool = False,
) -> str:
    """From surfaces to a solid — the documented routes. Selection params take a {SPEC}.
    cut_with_surface: a `surface` (face / sheet body / plane) that fully crosses the solid cuts it
        (flip = keep the other side; `bodies` limits which solids are cut). The hybrid workhorse:
        shape a solid's top with a freeform surface.
    knit_solid: knit `surfaces` (a watertight set) into a solid (Knit + Create Solid; if SolidWorks
        only closes the sheet, a Thicken fill-volume fallback forms the solid).
    thicken_fill: turn a CLOSED surface body (`surface`) into a solid (enclosed volume).
    intersect: solid from the region enclosed by `surfaces` (surfaces / planes / solids), no knitting
        needed; consume_surfaces deletes the surface bodies afterwards."""
    p = {"operation": operation}
    if operation == "cut_with_surface":
        p.update(surface=_json_list(surface or surfaces, "surface"), bodies=_json_list(bodies, "bodies"), flip=flip,
                 keep_piece_index=keep_piece_index)
    elif operation == "knit_solid":
        p.update(surfaces=_json_list(surfaces or surface, "surfaces"), tolerance=tolerance)
    elif operation == "thicken_fill":
        p.update(surface=_json_list(surface or surfaces, "surface"), merge=merge)
    else:
        p.update(bodies=_json_list(surfaces or bodies, "surfaces"), merge=merge, consume_surfaces=consume_surfaces)
    return _call("surface_to_solid", _clean(p))


@mcp.tool(structured_output=False)
@_spec_doc
def body_ops(
    operation: Literal["hide", "show", "delete", "keep", "combine", "split", "mirror", "move_copy"],
    bodies: str = "",
    mode: Literal["add", "subtract", "common"] = "add",
    tools: str = "",
    consume: bool = False,
    plane: str = "",
    merge: bool = True,
    knit: bool = False,
    translate: str = "",
    rotate_x: float = 0.0,
    rotate_y: float = 0.0,
    rotate_z: float = 0.0,
    copy: bool = False,
    copies: Annotated[int, Field(ge=1, le=100)] = 1,
) -> str:
    """Multibody management (master-model technique). `bodies` = {SPEC} of body specs
    ('[{"type":"body","index":n}]', indices from analyze_surface(mode='bodies')).
    hide / show: display only (construction surfaces out of the way); no feature.
    delete / keep: Delete/Keep Body feature. combine: mode add | subtract | common (first body = main).
    split: `tools` (planes / surfaces / sketches) split the body; all pieces kept.
    mirror: `bodies` about `plane` (plane / planar face), merge, knit (surface bodies).
    move_copy: translate '[dx,dy,dz]' (m) + rotate_x/y/z (rad), copy + copies."""
    p = {"operation": operation, "bodies": _json_list(bodies, "bodies")}
    if operation == "combine":
        p["mode"] = mode
    elif operation == "split":
        p.update(tools=_json_list(tools, "tools"), consume=consume)
    elif operation == "mirror":
        p.update(plane=_json_list(plane, "plane"), merge=merge, knit=knit)
    elif operation == "move_copy":
        p.update(translate=_json_list(translate, "translate"), rotate_x=rotate_x, rotate_y=rotate_y,
                 rotate_z=rotate_z, copy=copy, copies=copies)
    return _call("body_ops", _clean(p))


@mcp.tool(structured_output=False)
def reference_image(
    file_path: str,
    width: Annotated[float, Field(ge=0)] = 0.0,
    x: float = 0.0,
    y: float = 0.0,
) -> str:
    """Insert a Sketch Picture (product photo, side view, drawing) into the ACTIVE 2D sketch to trace
    curves over it — the usual start of an industrial-design surface model. Open the sketch first with
    create_sketch(plane=...). width = real width of the picture in meters (scales it); x/y = origin.
    file_path must exist on the SolidWorks computer (bmp / jpg / png / tif)."""
    return _call("reference_image", _clean({"file_path": file_path, "width": width, "x": x, "y": y}))


@mcp.tool(structured_output=False)
def set_appearance(
    targets: str,
    finish: Literal["", "cast_aluminum", "machined_aluminum", "titanium", "satin_steel", "chrome",
                    "polished_gold", "copper", "brass", "heat_blued_steel", "matte_black", "gloss_black",
                    "carbon", "red_anodized", "blue_anodized", "ceramic_white", "cobalt_glaze", "rubber",
                    "glass"] = "",
    color: str = "",
    shininess: Annotated[float, Field(ge=-1, le=1)] = -1,
    specular: Annotated[float, Field(ge=-1, le=1)] = -1,
    transparency: Annotated[float, Field(ge=-1, le=1)] = -1,
) -> str:
    """Colour + finish (display only; no feature, geometry unchanged). targets = JSON list of
    '{"type":"body","index":n}' / '{"type":"face","index":n}' (indices from analyze_surface) /
    '{"type":"feature","name":"..."}' / '{"type":"part"}'. finish = preset (metal / glaze / plastic
    look); color = '#RRGGBB' overrides the preset colour; shininess/specular/transparency 0..1 override
    (-1 = keep preset). Face colour wins over body, body over feature/part. Colour a product LAST,
    after the geometry is final."""
    p = {"targets": _json_list(targets, "targets"), "finish": finish or None, "color": color or None}
    for k, v in (("shininess", shininess), ("specular", specular), ("transparency", transparency)):
        if v >= 0:
            p[k] = v
    return _call("set_appearance", _clean(p))


@mcp.tool(structured_output=False)
def rebuild_execution(confirm: bool = False) -> str:
    """MAINTENANCE: rebuild the Curvex execution server (C#) from its source with build.ps1 and
    restart it — use after the source under execution/solidworks was updated. Stops the running
    execution server first (SolidWorks itself keeps running; open documents are untouched). Takes about
    a minute. Requires confirm=True. Returns the tail of the build log."""
    if not confirm:
        raise ToolError("rebuild_execution needs confirm=True (it stops and rebuilds the execution server).")
    import subprocess
    root = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
    build = os.path.join(root, "build.ps1")
    if os.name != "nt" or not os.path.isfile(build):
        raise ToolError(f"rebuild_execution runs only on the Windows install (build.ps1 not found at {build}).")
    subprocess.run(["taskkill", "/IM", "CurvexExecution.exe", "/F"], capture_output=True)
    try:
        r = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", build],
                           cwd=root, capture_output=True, timeout=900)
    except subprocess.TimeoutExpired:
        raise ToolError("build.ps1 did not finish within 15 minutes.") from None
    def _dec(b):
        try:
            return (b or b"").decode("utf-8")
        except UnicodeDecodeError:  # Windows PowerShell console output is in the OEM code page (cp857 on tr-TR)
            return (b or b"").decode("oem" if os.name == "nt" else "latin-1", "replace")
    out = _dec(r.stdout) + _dec(r.stderr)
    tail = "\n".join(out.strip().splitlines()[-25:])
    if r.returncode != 0:
        raise ToolError(f"build failed (exit {r.returncode}):\n{tail}")
    return f"REBUILT | the execution server starts on the next call\n{tail}"

# ---------------------------------------------------------------------------
# RESOURCE surface: the IR-generation recipe + the two cad-planner contract JSONs
#
# These were the `get_recipe(section=...)` tool until 2026-07-30 (ADR-069). They are now MCP
# *resources*: the content is large, near-static, identical for every caller and re-read
# constantly — exactly what `resources/read` + the 2026-07-28 `ttlMs`/`cacheScope` hints are for.
# MEASURED reason to move (not estimated): `get_recipe` cost 2,369 chars of `tools/list` on EVERY
# turn (2.97% of the 47-tool surface; 1,928 of it the docstring), paid whether or not any recipe
# was read. A resource read costs ~50 chars MORE than the equivalent tool result (the
# `uri`+`mimeType` wrapper), so the win is entirely the per-turn surface — which is why the tool
# had to GO, not sit beside the resources.
#
# Shape decided with the user (2026-07-30):
#   - EVERY section is its own STATIC resource. Probe finding: templated URIs are readable but
#     appear in NO listing (`resources/list` shows static entries only), so a template-only
#     surface would be undiscoverable. Static-per-section makes ONE `resources/list` the manifest.
#   - `recipe://usage/{section}` stays as a TEMPLATE ALIAS so a slug guessed from the index
#     still resolves. Concrete resources win over templates in the SDK's resolution order, so
#     the static entries above are never shadowed by it.
#   - Version lives in the BODY only (`Version: 0.21.0`), never in the URI: bumps must not
#     break the URI pointers embedded in the tool docstrings below.
#   - The FROZEN `slddrw-testing-recipe-usage.md` pair (ADR-063) is deliberately NOT served —
#     it stays a repo file; port from it consciously if a rule there is wanted again.
# The recipe's PRIVATE full edition (`recipe.md`) is NEVER served — it carries lesson history and
# provenance, is gitignored, and only the PUBLIC `-usage` twin appears on this surface.
# ---------------------------------------------------------------------------
_CAD_PLANNER_DIR = os.path.normpath(os.path.join(
    os.path.dirname(os.path.abspath(__file__)), "..", "..", "cad-planner"))

# The served section slugs, EXPLICIT (this replaces get_recipe's `Literal[...]`). The surface is
# under the user's control by decision: a new `## slug — title` in recipe-usage.md does NOT
# publish itself as a resource until it is added here, deliberately.
_RECIPE_SECTIONS = (
    "brief", "reference", "contract", "surface", "curves", "quality", "forward", "verification", "coverage",
)


def _recipe_sections():
    """Parse cad-planner/recipe-usage.md into its version header + {slug: (title, body)} by the
    '## slug — title' section headers. Read fresh on every call — the file ships with the server
    and is small; no caching keeps edits live without a reconnect."""
    path = os.path.join(_CAD_PLANNER_DIR, "recipe-usage.md")
    with open(path, "r", encoding="utf-8-sig") as fh:
        text = fh.read()
    sections = {}
    current = None
    for line in text.splitlines():
        if line.startswith("## ") and " — " in line:
            slug, _, title = line[3:].partition(" — ")
            current = slug.strip()
            sections[current] = [title.strip(), []]
        elif current is not None:
            sections[current][1].append(line)
    header = text.split("\n## ", 1)[0]  # the version/preamble block above the first section
    return header, {k: (t, "\n".join(body).strip()) for k, (t, body) in sections.items()}


def _recipe_section_text(section: str) -> str:
    """One section, rendered with its own `## slug — title` header restored.

    Read FRESH from disk on every call (via _recipe_sections), so editing recipe-usage.md goes
    live with no reconnect — only the registration metadata below is snapshotted at import."""
    _header, sections = _recipe_sections()
    if section not in sections:
        # MUST be ResourceError: the SDK re-raises ResourceError/MCPError verbatim but replaces any
        # other exception's message with a generic "Error creating resource from template <uri>"
        # (templates.py). Verified live — a plain ValueError left the caller with no idea what the
        # valid slugs were, and a model that guesses (e.g. 'drawing', which was in the retired
        # get_recipe enum but is not a section) needs the list to self-correct in one step.
        raise ResourceError(
            f"'{section}' is not a served recipe section. Served: "
            f"{', '.join(_RECIPE_SECTIONS)}. Read recipe://usage/index for the full surface.")
    title, body = sections[section]
    return f"## {section} — {title}\n\n{body}"


def _contract_json(filename: str) -> str:
    with open(os.path.join(_CAD_PLANNER_DIR, "contracts", filename),
              "r", encoding="utf-8-sig") as fh:
        return fh.read()


# ---------------------------------------------------------------------------
# The IR schema, as the MODEL needs it (payload trim, 2026-09-07)
# ---------------------------------------------------------------------------
# `feature-graph.schema.json` serves two audiences at once and only one of them is the model.
# Gate 3 (`pycompiler/tests/test_ir_schema_contract.py`) machine-diffs every ARRAY under
# `covered_subset` against ir_schema.py's frozensets, and the prose beside those arrays documents
# that contract for whoever maintains it. So the FILE cannot be trimmed — the trim happens HERE,
# at serve time, on the copy the model receives.
#
# Dropped for every profile (measured; none of it is model-facing):
#   _meta.status                                2,135 B — the version narrative (IR-ADR references,
#                                                         "do NOT freeze before the MAT v1 set
#                                                         arrives"): a developer's changelog.
#   covered_subset._note/._grammar_note/.assumptions
#                                               1,529 B — half of it gate 3's own machine-diff
#                                                         instructions ("every ARRAY in this block
#                                                         is diffed against ir_schema.py").
# The covered_subset ARRAYS are left untouched: ~1,400 B carrying the entire capability list, the
# highest-value bytes in the file.
_SCHEMA_DEV_ONLY_SUBSET_KEYS = ("_note", "_grammar_note", "assumptions")

# What a PROFILE drops on top of that. Two values, because only two of them mean anything:
# `part` keeps every feature type ON PURPOSE — a drawing job does not know it is sheet metal until
# R21 decides, so the sheet-metal vocabulary must stay reachable. (A 'sheet_metal' profile would
# therefore be byte-identical to 'part', and an 'assembly' profile identical to 'all'; offering
# either would advertise a filter that does not exist.)
_SCHEMA_PROFILE_DROPS = {
    "all": (),
}


def _feature_graph_schema_text(profile: str = "all") -> str:
    """`feature-graph.schema.json` with the developer-only blocks removed, re-serialized compactly.

    Falls back to the raw file if it will not parse: a malformed schema must still reach the caller
    (an unreadable capability registry is a loud failure, not a silent empty one).
    """
    raw = _contract_json("feature-graph.schema.json")
    try:
        doc = json.loads(raw)
    except ValueError:
        return raw
    meta = doc.get("_meta")
    if isinstance(meta, dict):
        meta.pop("status", None)
    subset = doc.get("covered_subset")
    if isinstance(subset, dict):
        for key in _SCHEMA_DEV_ONLY_SUBSET_KEYS:
            subset.pop(key, None)
    for key in _SCHEMA_PROFILE_DROPS.get(profile, ()):
        doc.pop(key, None)
    return json.dumps(doc, ensure_ascii=False, indent=1)


# ---------------------------------------------------------------------------
# Tool: get_recipe  (RESTORED 2026-09-03, ADR-077 — reverses ADR-069's retirement)
# ---------------------------------------------------------------------------
# ADR-069 moved the recipe from a TOOL to 13 MCP resources on a measured saving of 2,146 chars of
# `tools/list` per turn. The measurement was right; the assumption underneath it was not. MCP has
# three primitives and only ONE of them is in the MODEL's action space:
#
#     tool      tools/call       <- the model can call this
#     resource  resources/read   <- the CLIENT calls this; the model needs a host-provided bridge
#     prompt    prompts/get      <- the user invokes this
#
# ADR-069 probed the host and found it DID bridge resources for the model, so the migration looked
# safe. That bridge is gone: neither this host nor the one running the isolated tests exposes any
# `ReadMcpResource`-style tool, so the recipe left the model's action space entirely. Two isolated
# reconstructions of f-3 both reported they could not read `recipe://usage/reverse` and proceeded
# on their own judgement — which is exactly the "a resource no host reads is WORSE than a tool"
# risk ADR-069 named and accepted. A server cannot push a resource at a model; the only handle we
# can put in a model's hand is a TOOL. So the tool comes back.
#
# The RESOURCES STAY. They are spec-correct, the user can attach them by hand, and a host that
# does bridge them still benefits. Both channels read the same `recipe-usage.md` on every call, so
# there is exactly one copy of the rules and no sync burden.
@mcp.tool(structured_output=False)
def get_recipe(
    section: Literal["index", "brief", "reference", "contract", "surface", "curves", "quality", "forward", "verification",
                     "coverage", "feature_graph_schema"] = "index",
) -> str:
    """The Curvex surface-modeling recipe — REQUIRED READING before building surfaces or writing a
    surface Feature Graph IR. Served section-by-section so token cost stays proportional to the task.
    'brief' (ALWAYS FIRST for any product design: the questions to ask, defaults, directions),
    'reference' (verifying the model against a reference image — cheap numeric check first),
    'surface' (selection specs, marks, indices, the curve -> surface -> trim/knit -> thicken workflow),
    'curves' (3D splines, equation splines, spline handles), 'quality' (validate classifications,
    continuity G0..G3, deviation — how to read the numbers), 'forward' (authoring the curvex-1.0 IR for
    submit_feature_graph), 'verification' (what counts as done), 'coverage' (what is runtime-verified
    and what is not). section='feature_graph_schema': the curvex-1.0 IR schema / capability registry JSON.
    Also published as recipe://usage/* and schema://feature-graph resources. Read-only."""
    if section == "feature_graph_schema":
        return _feature_graph_schema_text("all")
    header, sections = _recipe_sections()
    if section == "index":
        toc = "\n".join(f"- {slug} — {title}" for slug, (title, _b) in sections.items())
        return (f"{header.strip()}\n\nSections (pass as `section`):\n{toc}\n"
                "- feature_graph_schema — the curvex-1.0 IR schema / capability registry (JSON)")
    return _recipe_section_text(section)


@mcp.resource("recipe://usage/index", name="recipe_index", mime_type="text/markdown",
              description="START HERE: the Curvex surface recipe version header + every section URI.")
def _recipe_index() -> str:
    """The table of contents, generated from the file so it can never drift from what is served."""
    header, sections = _recipe_sections()
    lines = []
    for slug in _RECIPE_SECTIONS:
        title = (sections.get(slug) or ("(missing from recipe-usage.md)",))[0]
        lines.append(f"- recipe://usage/{slug} — {title}")
    return (
        f"{header.strip()}\n\n"
        f"Sections (read by URI):\n" + "\n".join(lines) + "\n\n"
        "Contracts:\n"
        "- schema://feature-graph — the curvex-1.0 surface IR schema / capability registry (JSON).\n\n"
        "Reading order — interactive surface work: surface + curves, then quality before calling\n"
        "anything done. IR (submit_feature_graph): forward + schema://feature-graph, then verification."
    )


def _register_recipe_sections() -> None:
    """Register one STATIC resource per served section.

    Static (not template-only) because a templated URI appears in NO listing — `resources/list`
    carries concrete resources only — so this is what makes the rule set DISCOVERABLE: one
    `resources/list` call returns every section with its title as the description.

    Titles are snapshotted at import for the descriptions (the listing metadata is fixed at
    registration time); the BODIES stay fresh per read. A missing/unreadable recipe-usage.md
    degrades to a generic description instead of killing the MCP server at startup — the same
    stance as the lazily-imported compiler.
    """
    try:
        _header, sections = _recipe_sections()
    except OSError:
        sections = {}
    for slug in _RECIPE_SECTIONS:
        title = (sections.get(slug) or ("",))[0]
        reader = (lambda s: lambda: _recipe_section_text(s))(slug)
        reader.__name__ = f"_recipe_{slug}"
        mcp.resource(
            f"recipe://usage/{slug}",
            name=f"recipe_{slug}",
            mime_type="text/markdown",
            description=(f"Curvex recipe — {title}" if title
                         else f"Curvex recipe section '{slug}' (see recipe://usage/index)"),
        )(reader)


_register_recipe_sections()


@mcp.resource("recipe://usage/{section}", name="recipe_section", mime_type="text/markdown",
              description="Alias: any recipe-usage.md section by slug. The per-section URIs above "
                          "are the discoverable form; this only catches a slug read off the index.")
def _recipe_section_alias(section: str) -> str:
    return _recipe_section_text(section)


@mcp.resource("schema://feature-graph", name="feature_graph_schema",
              mime_type="application/json",
              description="The Curvex surface Feature Graph IR schema (curvex-1.0) AND capability "
                          "registry — the node types curvex_compiler accepts. What is not in it cannot be "
                          "built. Read before calling submit_feature_graph.")
def _feature_graph_schema() -> str:
    # Same trimmed copy the tool serves at profile='all' — one shape, whichever channel reaches
    # the model. A resource URI takes no arguments, so the resource is always the full registry.
    return _feature_graph_schema_text("all")


def _call_raw(tool_name: str, params: dict) -> dict:
    """Like _call() but returns the RAW ExecutionResponse dict (no string mapping, no raise).

    Used by adapter-side orchestration (submit_feature_graph's fresh document). Same one-shot
    resync-retry on INVALID_STATE_VERSION."""
    global _state_version
    response = call_tool(tool_name, _next_operation_id(), _state_version, params)
    if _is_state_mismatch(response):
        _state_version = get_state()
        response = call_tool(tool_name, _next_operation_id(), _state_version, params)
    _update_state_version(response)
    return response


# ---------------------------------------------------------------------------
# Tool: submit_feature_graph  (the IR door — intent → curvex-1.0 IR → curvex_compiler → SolidWorks.
# Curvex keeps ONE door; the original's rebuild_from_ir / analyze_drawing doors were dropped
# with the solid / drawing vocabulary. Never fork the compiler.)
# ---------------------------------------------------------------------------
def _resync_state_version() -> int:
    """Realign the adapter's local state_version with the authoritative GET /state.

    A submit_feature_graph run performs MANY execution ops (each bumping state_version) OUTSIDE the
    normal _call() path, so afterwards — success OR failure — we resync the local value, or the NEXT
    normal tool call would fail INVALID_STATE_VERSION (KNOWN-LIMITATIONS #5)."""
    global _state_version
    try:
        _state_version = get_state()
    except Exception:  # noqa: BLE001
        pass
    return _state_version


def _run_graph(graph_obj, fresh_document):
    """The ONE path from a surface Feature Graph to live geometry (IR-ADR-005: never fork the compiler).

    Returns (text, ok, state_version). On failure `text` is already a complete FAILED line."""
    if fresh_document:
        opened = _call_raw("open_new_part", {})
        if opened.get("status") != "COMPLETED":
            err = opened.get("error") or {}
            return (f"FAILED | OPEN_NEW_PART_FAILED | {err.get('code')}: {err.get('message')}",
                    False, _state_version)

    # Lazy import: a missing compiler tree degrades to a clean tool error instead of killing the
    # whole MCP server at startup.
    try:
        from ir_execution_port import run_feature_graph
    except Exception as ex:  # noqa: BLE001
        return f"FAILED | COMPILER_UNAVAILABLE | {ex}", False, _state_version

    # NEVER let an exception crash the MCP server; resync state_version regardless — one run
    # performs MANY state-bumping sub-ops outside _call().
    try:
        result = run_feature_graph(graph_obj)
    except Exception as ex:  # noqa: BLE001
        sv = _resync_state_version()
        return (f"FAILED | UNEXPECTED | {type(ex).__name__}: {ex} | state_version resynced to {sv}",
                False, sv)
    return result.summary(), result.status == "COMPLETED", _resync_state_version()


@mcp.tool(structured_output=False)
def submit_feature_graph(graph: str, fresh_document: bool = True) -> str:
    """(For a new product: brief the user first — get_recipe('brief').)
    Build surfaces from a Curvex surface Feature Graph IR (version curvex-1.0) in ONE call — the
    deterministic curvex_compiler lowers each node to the surface / curve / sketch tools and threads runtime
    feature names between nodes.

    Prefer this for a multi-step surface build whose steps you can state up front (sketches -> curves ->
    surfaces -> trim / knit -> thicken -> verify). Use the individual tools for exploratory work,
    recovery of one failed node, or anything the vocabulary cannot express.

    graph: JSON STRING, e.g.
      {"version":"curvex-1.0","units":"m","expect":"open","nodes":[
        {"id":"p1","type":"sketch","on":"front","entities":[{"kind":"spline","points":[-0.05,0,0,0.02,0.05,0]}]},
        {"id":"pl","type":"plane","datum":"front","offset":0.08},
        {"id":"p2","type":"sketch","on":{"node":"pl"},"entities":[{"kind":"spline","points":[-0.05,0.01,0,0.03,0.05,0.01]}]},
        {"id":"s1","type":"loft_surface","profiles":[{"node":"p1"},{"node":"p2"}]},
        {"id":"v1","type":"verify","expect":"open"}]}
    Read schema://feature-graph (or get_recipe('feature_graph_schema')) and recipe 'forward' first.
    Node types: plane, sketch, sketch_3d, curve, surface, sweep_surface, loft_surface, boundary_surface,
    fill_surface, trim_surface, extend_surface, untrim_surface, knit_surface, thicken_surface,
    fillet_surface, split_surface, edit_face, verify, continuity_check, and the HYBRID nodes
    solid_feature (feature=extrude|cut|revolve|revolve_cut|sweep|sweep_cut|loft), solid_modify
    (operation=shell|draft|fillet|chamfer), surface_to_solid, body_ops, rename (target + new_name),
    save (file_path), export (format STEP|IGES|STL, file_path), appearance (targets + finish/color,
    see set_appearance) — a whole product, from curves to the
    saved STEP, in ONE call. Each separate tool call costs a full model round trip, so prefer one graph
    per design phase over many single calls. {"node": "<earlier id>"}
    references are replaced by runtime names. Units METERS / RADIANS. Tree order is law.
    verify / continuity_check nodes (and graph-level "expect") FAIL the build when the geometry does not
    meet them — a graph that only "ran" is not a success.
    fresh_document (default True): open a new part first; False builds into the active part.

    Returns COMPLETED n/n with the created feature names and verification results, or FAILED with the
    node, the step and how far it got. CAD ops are NOT transactional — partial geometry remains (reported,
    never hidden). state_version is resynced after every run."""
    try:
        graph_obj = json.loads(graph)
    except Exception as ex:  # noqa: BLE001
        return f"FAILED | INVALID_JSON | the graph is not valid JSON: {ex}"

    text, ok, sv = _run_graph(graph_obj, fresh_document)
    if not ok and not text.startswith("FAILED"):
        text = "FAILED | " + text
    return text + (f" | state_version={sv}" if ok else "")


# ---------------------------------------------------------------------------
# Tool-surface normalisation (prompt cost)
# ---------------------------------------------------------------------------
def _normalize_tool_surface() -> None:
    """Undo three SDK artefacts that ride in the tools/list prompt on every turn.

    1. Docstrings keep their source indentation (the SDK does not dedent them).
    2. Every parameter gets an auto-generated `title` that just re-spells its own name.
    3. `additionalProperties` is absent, so a typo'd param name is not rejected by the
       schema — the P0.4 stance is to reject at the MCP layer, before any REST/COM
       round-trip, so put it back.

    `Tool.description` / `Tool.parameters` are plain mutable fields that `list_tools()`
    reads at call time, so one pass after registration is enough. Without this the payload
    is ~9% larger than the FastMCP surface it replaced; with it, ~2% smaller.

    Touches `mcp._tool_manager` (private). The public alternative is the `middleware`
    hook, which the SDK marks provisional — revisit if this breaks on an SDK bump; the
    schema-contract test is what catches it.
    """
    for tool in mcp._tool_manager.list_tools():
        if tool.description:
            tool.description = inspect.cleandoc(tool.description)
        schema = tool.parameters
        if isinstance(schema, dict):
            schema.pop("title", None)
            for prop in (schema.get("properties") or {}).values():
                if isinstance(prop, dict):
                    prop.pop("title", None)
            schema.setdefault("additionalProperties", False)


_normalize_tool_surface()


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------
if __name__ == "__main__":
    mcp.run()
