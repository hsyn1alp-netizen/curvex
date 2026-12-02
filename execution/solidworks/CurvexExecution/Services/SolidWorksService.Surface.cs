// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// Surface creation and modification tools. Every method goes through RunSurfaceWrite (SurfaceCore.cs),
// which owns the guard preamble, the tree diff, the feature-health check and the body-count
// post-conditions. A method body only (1) resolves its selections with explicit marks, (2) calls ONE
// SolidWorks API, and (3) states what must be true afterwards.
//
// Selection marks used below follow the SolidWorks API documentation for each call. Where a mark could
// not be verified offline, the tool accepts a per-spec "mark" override and the documentation marks the
// tool as runtime-unverified (README_TR.md, "Doğrulama seviyeleri").
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using CurvexExecution.Models;

namespace CurvexExecution.Services
{
    public partial class SolidWorksService
    {
        // =========================================================================================
        // create_surface : planar | extruded | revolved | offset | ruled | mid_surface
        // =========================================================================================
        public ExecutionResponse CreateSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "create_surface", true, (doc, p, topo) =>
            {
                string type = (PS(p, "type") ?? "").ToLowerInvariant();
                var fm = doc.FeatureManager;
                bool first = true;
                string err;
                switch (type)
                {
                    case "planar":
                    {
                        // Boundary: a closed planar sketch, or a closed set of planar edges.
                        var boundary = PA(p, "boundary") ?? SketchSpec(p);
                        if (boundary == null) return WriteOutcome.Fail("MISSING_PARAMETER", "planar requires 'sketch' or 'boundary' (closed planar sketch or edges).");
                        if ((err = SelectGroup(doc, topo, boundary, 0, ref first, "boundary")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        bool ok = doc.InsertPlanarRefSurface();
                        if (!ok) return WriteOutcome.Fail("API_REJECTED", "InsertPlanarRefSurface returned false (boundary not closed/planar?).");
                        return new WriteOutcome { MinSheetBodyDelta = 1 };
                    }
                    case "extruded":
                    {
                        var sk = SketchSpec(p);
                        if (sk == null) return WriteOutcome.Fail("MISSING_PARAMETER", "extruded requires 'sketch' (open or closed profile).");
                        if ((err = SelectGroup(doc, topo, sk, 0, ref first, "sketch")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        double d1 = PD(p, "depth", 0), d2 = PD(p, "depth2", 0);
                        string ec = (PS(p, "end_condition") ?? "blind").ToLowerInvariant();
                        if (d1 <= 0 && ec != "through_all") return WriteOutcome.Fail("MISSING_PARAMETER", "extruded requires depth > 0 (meters).");
                        int t1 = ec == "mid_plane" ? SwLit.EndCondMidPlane : (ec == "through_all" ? SwLit.EndCondThroughAll : SwLit.EndCondBlind);
                        bool both = d2 > 0 && t1 == SwLit.EndCondBlind;
                        double draft = PD(p, "draft_angle", 0);
                        bool cap = PB(p, "cap_ends", false);
                        fm.FeatureExtruRefSurface3(!both, PB(p, "reverse", false), SwLit.StartSketchPlane, 0.0,
                            t1, SwLit.EndCondBlind, d1, d2,
                            draft != 0, draft != 0 && both, PB(p, "draft_outward", false), PB(p, "draft_outward", false), Math.Abs(draft), Math.Abs(draft),
                            false, false, false, false, cap, cap && both, false, false);
                        return new WriteOutcome { MinSheetBodyDelta = 1 };
                    }
                    case "revolved":
                    {
                        var sk = SketchSpec(p);
                        if (sk == null) return WriteOutcome.Fail("MISSING_PARAMETER", "revolved requires 'sketch' (profile containing a centerline, or pass 'axis').");
                        if ((err = SelectGroup(doc, topo, sk, 0, ref first, "sketch")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var axis = PA(p, "axis");
                        if (axis != null && (err = SelectGroup(doc, topo, axis, PI(p, "axis_mark", 16), ref first, "axis")) != null)
                            return WriteOutcome.Fail("SELECTION_FAILED", err);
                        double ang = PD(p, "angle", 2 * Math.PI), ang2 = PD(p, "angle2", 0);
                        string rt = (PS(p, "revolve_type") ?? "one_direction").ToLowerInvariant();
                        int revType = rt == "mid_plane" ? SwLit.RevolveMidPlane : (rt == "two_direction" ? SwLit.RevolveTwoDirection : SwLit.RevolveOneDirection);
                        var f = fm.InsertRevolvedRefSurface(ang, PB(p, "reverse", false), ang2, revType) as IFeature;
                        return new WriteOutcome { Feature = f, MinSheetBodyDelta = 1 };
                    }
                    case "offset":
                    {
                        var faces = PA(p, "faces");
                        if (faces == null) return WriteOutcome.Fail("MISSING_PARAMETER", "offset requires 'faces' (face specs, e.g. [{\"type\":\"face\",\"index\":3}]).");
                        if ((err = SelectGroup(doc, topo, faces, 0, ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        double dist = PD(p, "distance", 0);
                        doc.InsertOffsetSurface(Math.Abs(dist), PB(p, "reverse", dist < 0));
                        return new WriteOutcome { MinSheetBodyDelta = 1 };
                    }
                    case "ruled":
                    {
                        var edges = PA(p, "edges");
                        if (edges == null) return WriteOutcome.Fail("MISSING_PARAMETER", "ruled requires 'edges'.");
                        // API remarks (InsertRuledSurfaceFromEdge2): the edge must be selected with MARK 4 (the
                        // default adjacent face is used) or MARK 6 (the alternate face). Mark 0 builds a feature
                        // with rebuild error 1 — the runtime failure seen on 14.11.2026.
                        int edgeMark = PB(p, "alternate_face", false) ? 6 : 4;
                        if ((err = SelectGroup(doc, topo, edges, edgeMark, ref first, "edges")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var refDir = PA(p, "direction_ref");
                        if (refDir != null && (err = SelectGroup(doc, topo, refDir, PI(p, "direction_mark", 1), ref first, "direction_ref")) != null)
                            return WriteOutcome.Fail("SELECTION_FAILED", err);
                        string rt = (PS(p, "ruled_type") ?? "normal").ToLowerInvariant();
                        int rtype = rt == "tangent" ? SwEnum.GetLike("Ruled", SwLit.RuledTangent, "Tangent")
                                  : rt == "tapered_to_vector" ? SwEnum.GetLike("Ruled", SwLit.RuledTaperedToVector, "Tapered")
                                  : rt == "perpendicular_to_vector" ? SwEnum.GetLike("Ruled", SwLit.RuledPerpToVector, "Perpendicular", "Perp")
                                  : rt == "sweep" ? SwEnum.GetLike("Ruled", SwLit.RuledSweep, "Sweep")
                                  : SwEnum.GetLike("Ruled", SwLit.RuledNormal, "Normal");
                        if (PI(p, "ruled_type_raw", -1) >= 0) rtype = PI(p, "ruled_type_raw", 0);
                        double len = PD(p, "distance", 0);
                        if (len <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", "ruled requires distance > 0 (meters).");
                        var v = PA(p, "vector");
                        bool coord = v != null && v.Count == 3;
                        double vx = coord ? v[0].Value<double>() : 0, vy = coord ? v[1].Value<double>() : 0, vz = coord ? v[2].Value<double>() : 0;
                        bool fpd = PB(p, "flip_pull_dir", false), fd = PB(p, "flip_dir", false), tas = PB(p, "trim_and_sew", false), con = PB(p, "connect_surface", true);
                        double ang = PD(p, "angle", 0);
                        // the selected edges (objects) for re-selection and the kernel route
                        var smR = doc.SelectionManager as ISelectionMgr;
                        var edgeObjs = new List<object>();
                        for (int k = 1; k <= SelectedCount(doc); k++) { var o = smR.GetSelectedObject6(k, -1); if (o is IEdge) edgeObjs.Add(o); }
                        var edgeIds = PersistIds(doc, edgeObjs);
                        // Route ladder (18.11.2026): native ruled feature (documented mark, then the other
                        // connect setting); if neither builds a HEALTHY feature, the SOLIDWORKS kernel computes
                        // the same ruled surface (IModeler.CreateRuledSurfaceFromEdge) and it is inserted as a
                        // body feature (non-parametric — said in the result).
                        var attemptsR = new JArray();
                        var before = FeatureNames(doc);
                        foreach (var route in new[] { "native", "native_mark1", "native_alt_connect", "kernel", "geometric_loft" })
                        {
                            var att = new JObject { ["route"] = route }; attemptsR.Add(att);
                            edgeObjs = Resolve(doc, edgeIds, edgeObjs);
                            IFeature fr = null;
                            try
                            {
                                if (route == "kernel")
                                    fr = RuledViaModeler(doc, edgeObjs, rtype, len, fpd, fd, tas, ang, coord, vx, vy, vz, con, att);
                                else if (route == "geometric_loft")
                                    fr = RuledViaLoft(doc, edgeObjs, rt, len, ang, fd, coord ? new[] { vx, vy, vz } : null, att);
                                else
                                {
                                    doc.ClearSelection2(true);
                                    SelectObjects(doc, edgeObjs, route == "native_mark1" ? 1 : edgeMark);
                                    bool c2 = route == "native_alt_connect" ? !con : con;
                                    fr = fm.InsertRuledSurfaceFromEdge2(rtype, len, fpd, fd, route == "native" ? tas : false, ang, coord, vx, vy, vz, c2) as IFeature;
                                }
                            }
                            catch (Exception ex) { att["error"] = ex.Message; }
                            if (fr == null) fr = LastNewFeature(doc, before);
                            if (fr == null) { if (att["result"] == null) att["result"] = "no feature"; continue; }
                            if (!FeatureHealthy(fr)) { att["result"] = "feature has a rebuild error — deleted"; DeleteFeatureSafe(doc, fr); before = FeatureNames(doc); continue; }
                            att["result"] = "built"; att["feature"] = fr.Name;
                            var ex2 = new JObject { ["route"] = route, ["attempts"] = attemptsR };
                            if (route == "kernel") ex2["note"] = "built by the SOLIDWORKS kernel as a body feature (not editable as a Ruled Surface feature)";
                            if (route == "geometric_loft") ex2["note"] = "built as a loft/boundary from the edge to a computed offset curve (3D sketch) — the same ruled geometry; details.attempts shows which";
                            return new WriteOutcome { Feature = fr, MinSheetBodyDelta = 1, Extra = ex2 };
                        }
                        return WriteOutcome.Fail("FEATURE_NOT_CREATED", "ruled: neither the native Ruled Surface feature nor the kernel route produced a healthy surface. attempts=" + attemptsR.ToString(Newtonsoft.Json.Formatting.None));
                    }
                    case "mid_surface":
                    {
                        var faces = PA(p, "faces");
                        if (faces == null || faces.Count < 2) return WriteOutcome.Fail("MISSING_PARAMETER", "mid_surface requires 'faces' as face pairs (even count, opposing faces of one solid).");
                        if ((err = SelectGroup(doc, topo, faces, 0, ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var f0 = faces[0] as JObject;
                        int fi = f0 != null ? PI(f0, "index", -1) : -1;
                        if (fi < 0 || fi >= topo.Faces.Count) return WriteOutcome.Fail("INVALID_PARAMETER", "mid_surface: faces[0] must be a face index spec (the owning body is taken from it).");
                        var bodyOfFace = topo.Bodies[topo.FaceBody[fi]].Body;
                        fm.InsertMidSurface(bodyOfFace as Body2, doc as ModelDoc2, PD(p, "placement", 0.5), PB(p, "knit", true));
                        return new WriteOutcome { MinSheetBodyDelta = 1 };
                    }
                    default:
                        return WriteOutcome.Fail("INVALID_PARAMETER", $"create_surface type '{type}' unknown (planar, extruded, revolved, offset, ruled, mid_surface).");
                }
            });
        }

        // 'sketch' param → a one-element spec array (sketch by name).
        // Accepts a bare name ('Sketch1') OR a selection-spec array/object, like every other selection
        // parameter (runtime finding 14.11.2026: a spec array passed here was looked up as a NAME).
        internal static JArray SketchSpec(JObject p, string key = "sketch")
        {
            var tok = p?[key];
            if (tok == null || tok.Type == JTokenType.Null) return null;
            if (tok is JArray ja) return ja.Count > 0 ? ja : null;
            if (tok is JObject jo) return new JArray(jo);
            string s = tok.ToString().Trim();
            if (string.IsNullOrEmpty(s)) return null;
            if (s.StartsWith("[") || s.StartsWith("{"))
            {
                try { var t = JToken.Parse(s); return t is JArray a ? a : new JArray(t); } catch { }
            }
            return new JArray(new JObject { ["type"] = "sketch", ["name"] = s });
        }

        // =========================================================================================
        // sweep_surface — profile mark 1, path mark 4, guide curves mark 2
        // =========================================================================================
        public ExecutionResponse SweepSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "sweep_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                bool circular = PB(p, "circular_profile", false);
                var profile = PA(p, "profile");
                var path = PA(p, "path");
                if (path == null) return WriteOutcome.Fail("MISSING_PARAMETER", "sweep_surface requires 'path' (sketch / curve / edges).");
                if (!circular && profile == null) return WriteOutcome.Fail("MISSING_PARAMETER", "sweep_surface requires 'profile' unless circular_profile=true.");
                if (!circular && (err = SelectGroup(doc, topo, profile, 1, ref first, "profile")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                if ((err = SelectGroup(doc, topo, path, 4, ref first, "path")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                if ((err = SelectGroup(doc, topo, PA(p, "guides"), 2, ref first, "guides")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                double dia = PD(p, "circular_diameter", 0);
                if (circular && dia <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", "circular_profile requires circular_diameter > 0 (meters).");
                var f = doc.FeatureManager.InsertSweepSurface3(
                    PB(p, "propagate", false), PI(p, "twist_control", SwLit.TwistFollowPath), PB(p, "keep_tangency", false),
                    PB(p, "advanced_smoothing", false), PI(p, "start_tangency", SwLit.TangencyNone), PI(p, "end_tangency", SwLit.TangencyNone),
                    PI(p, "path_align", SwLit.TangencyNone), true, true, PD(p, "twist_angle", 0), PB(p, "merge_smooth_faces", true),
                    circular, dia, PI(p, "direction", 0));
                return new WriteOutcome { Feature = f, MinSheetBodyDelta = 1 };
            });
        }

        // =========================================================================================
        // loft_surface — profiles mark 1 (in order), guide curves mark 2
        // Loft connectors have no API (documented limitation).
        // =========================================================================================
        public ExecutionResponse LoftSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "loft_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var profiles = PA(p, "profiles");
                if (profiles == null || profiles.Count < 2) return WriteOutcome.Fail("MISSING_PARAMETER", "loft_surface requires 'profiles' with at least 2 entries, in loft order.");
                if ((err = SelectGroup(doc, topo, profiles, 1, ref first, "profiles")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                if ((err = SelectGroup(doc, topo, PA(p, "guides"), 2, ref first, "guides")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                doc.InsertLoftRefSurface2(PB(p, "closed", false), PB(p, "keep_tangency", false), PB(p, "force_non_rational", false),
                    PD(p, "tess_tolerance_factor", 1.0), (short)PI(p, "start_tangency", SwLit.TangencyNone), (short)PI(p, "end_tangency", SwLit.TangencyNone));
                return new WriteOutcome { MinSheetBodyDelta = 1 };
            });
        }

        // =========================================================================================
        // boundary_surface — InsertNetBlend2, per the official "Insert Boundary Surface Feature" example:
        //   direction-1 curves MARK 8193, direction-2 curves MARK 16385 (marks 1/2 crashed SOLIDWORKS with
        //   RPC_E_SERVERFAULT on 14.11.2026); SetNetBlendCurveData for EVERY curve (0-based direction) and
        //   SetNetBlendDirectionData for every used direction BEFORE the insert; TessTolFactor 0.0001.
        // =========================================================================================
        public ExecutionResponse BoundarySurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "boundary_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var d1 = PA(p, "direction1");
                var d2 = PA(p, "direction2");
                if (d1 == null || d1.Count < 1) return WriteOutcome.Fail("MISSING_PARAMETER", "boundary_surface requires 'direction1' curves (>= 1; >= 2 when direction2 is empty).");
                int n1 = d1.Count, n2 = d2?.Count ?? 0;
                if (n2 == 0 && n1 < 2) return WriteOutcome.Fail("MISSING_PARAMETER", "with a single direction, boundary_surface needs at least 2 curves.");
                if ((err = SelectGroup(doc, topo, d1, PI(p, "direction1_mark", 8193), ref first, "direction1")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                if ((err = SelectGroup(doc, topo, d2, PI(p, "direction2_mark", 16385), ref first, "direction2")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                if (SelectedCount(doc) != n1 + n2)
                    return WriteOutcome.Fail("SELECTION_FAILED", $"expected {n1 + n2} selected curves, SolidWorks holds {SelectedCount(doc)} (a sketch with several open contours counts once — pass sketch_segment specs instead).");
                var fm = doc.FeatureManager;

                // Per-curve data: defaults for every curve, then the caller's overrides.
                // curve_tangency: [{"direction":1|2,"index":0,"tangent_type":0,"draft_angle":0,"tangent_length":1}]
                var tan = new Dictionary<string, JObject>();
                foreach (var t in (PA(p, "curve_tangency") ?? new JArray()).OfType<JObject>())
                    tan[PI(t, "direction", 1) + ":" + PI(t, "index", 0)] = t;
                for (int dir = 1; dir <= 2; dir++)
                {
                    int n = dir == 1 ? n1 : n2;
                    for (int i = 0; i < n; i++)
                    {
                        tan.TryGetValue(dir + ":" + i, out JObject t);
                        fm.SetNetBlendCurveData((short)(dir - 1), (short)i, (short)PI(t, "tangent_type", 0),
                            PD(t, "draft_angle", 0), PD(t, "tangent_length", 1.0), PB(t, "apply_all", true));
                    }
                }
                var dopt = new Dictionary<int, JObject>();
                foreach (var t in (PA(p, "direction_options") ?? new JArray()).OfType<JObject>()) dopt[PI(t, "direction", 1)] = t;
                // Official "Insert Boundary Surface" example: direction data is set for BOTH directions, even
                // when direction 2 has no curves.
                for (int dir = 1; dir <= 2; dir++)
                {
                    dopt.TryGetValue(dir, out JObject t);
                    fm.SetNetBlendDirectionData((short)(dir - 1), (short)PI(t, "influence_type", 32), (short)PI(t, "trim_curves", 0),
                        PB(t, "closed", false), PB(t, "split_surfaces", false));
                }
                // Argument list exactly as the official example: (2, n1, n2, False, 0.0001, False, True, True, True,
                // False, -1, -1, False, -1, False, False, -1, False, -1, True|ForceNonRational, False).
                var f = fm.InsertNetBlend2((short)PI(p, "blend_type_raw", SwLit.NetBlendTypeBoundarySurface), (short)n1, (short)n2,
                    false, PD(p, "tess_tolerance_factor", 0.0001), false, true, true, true,
                    false, -1, -1, false, -1, false, false, -1, false, -1, PB(p, "force_non_rational", true), false);
                return new WriteOutcome { Feature = f, MinSheetBodyDelta = 1 };
            });
        }

        // =========================================================================================
        // fill_surface — InsertFillSurface2. API remarks: boundary curves mark 1, boundary with CONTACT
        // curvature control mark 257, with TANGENT control mark 513, constraint / internal curves mark 4.
        // VCurvatureControlType holds swContactType_e values, resolved from the installed swconst.
        // =========================================================================================
        public ExecutionResponse FillSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "fill_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var boundary = PA(p, "boundary");
                if (boundary == null || boundary.Count < 1) return WriteOutcome.Fail("MISSING_PARAMETER", "fill_surface requires 'boundary' (edges / sketch segments forming a closed loop).");
                string ctl = (PS(p, "curvature_control") ?? "contact").ToLowerInvariant();
                var perEdge = PA(p, "curvature_control_per_edge");
                var dirFaceSpecs = PA(p, "direction_faces");
                int vContact = SwEnum.GetLike("ContactType", SwLit.FillContact, "swContact");
                int vTangent = SwEnum.GetLike("ContactType", SwLit.FillTangent, "swTangent", "swTangency", "Tangen");
                int vCurv = SwEnum.GetLike("ContactType", SwLit.FillCurvature, "swCurvature", "Curvature");
                var sm = doc.SelectionManager as ISelectionMgr;

                // 1) resolve the boundary entities once (selection, then read back the objects)
                var bObjs = new List<object>(); var bCtl = new List<string>();
                for (int i = 0; i < boundary.Count; i++)
                {
                    string c = perEdge != null && i < perEdge.Count ? perEdge[i].ToString().ToLowerInvariant() : ctl;
                    int before = SelectedCount(doc);
                    if ((err = SelectSpec(doc, topo, boundary[i], !first, 1)) != null) return WriteOutcome.Fail("SELECTION_FAILED", $"boundary[{i}]: {err}");
                    first = false;
                    for (int k = before + 1; k <= SelectedCount(doc); k++) { var o = sm.GetSelectedObject6(k, -1); if (o != null) { bObjs.Add(o); bCtl.Add(c); } }
                }
                var constraints = PA(p, "constraint_curves");
                int cBefore = SelectedCount(doc);
                if ((err = SelectGroup(doc, topo, constraints, 4, ref first, "constraint_curves")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                var cObjs = new List<object>();
                for (int k = cBefore + 1; k <= SelectedCount(doc); k++) { var o = sm.GetSelectedObject6(k, -1); if (o != null) cObjs.Add(o); }

                bool merge = PB(p, "merge_result", false);
                int opts = PI(p, "options_raw", -1);
                if (opts < 0)
                {
                    opts = 0;
                    if (PB(p, "optimize", false)) opts |= SwEnum.GetLike("FillSurfaceOptions", 0, "swOptimizeSurface", "Optimize");
                    if (merge) opts |= SwEnum.GetLike("FillSurfaceOptions", 0, "swMergeResult", "Merge");
                    if (PB(p, "try_form_solid", false)) opts |= SwEnum.GetLike("FillSurfaceOptions", 0, "swTryFormSolid", "Solid");
                    if (PB(p, "reverse", false)) opts |= SwEnum.GetLike("FillSurfaceOptions", 0, "swReverseDirection", "Reverse");
                }
                int res = PI(p, "resolution", 3);
                bool anyNonContact = bCtl.Any(c => c != "contact");

                // CONTACT only: the runtime-verified route, unchanged (arrays, mark 1).
                if (!anyNonContact)
                {
                    var fc = doc.FeatureManager.InsertFillSurface2(res, opts, bObjs.ToArray(), bObjs.Select(o => vContact).ToArray(), null, cObjs.Count > 0 ? cObjs.ToArray() : null);
                    return new WriteOutcome
                    {
                        Feature = fc, MinSheetBodyDelta = merge ? (int?)null : 1, RequireFaceChange = merge,
                        Extra = new JObject { ["route"] = "contact arrays", ["options"] = opts }
                    };
                }

                // 2) TANGENT / CURVATURE: the face each boundary must blend into ("faces to use for direction",
                //    API: VFaces). Default = the face adjacent to the boundary edge; direction_faces overrides.
                var dirFaces = new List<object>();
                for (int i = 0; i < bObjs.Count; i++)
                {
                    IFace2 df = null;
                    if (dirFaceSpecs != null && i < dirFaceSpecs.Count && dirFaceSpecs[i] is JObject js && js.Value<string>("type") == "face")
                    {
                        int fi = js.Value<int>("index");
                        if (fi >= 0 && fi < topo.Faces.Count) df = topo.Faces[fi];
                    }
                    if (df == null && bObjs[i] is IEdge be)
                    {
                        try { var adj = be.GetTwoAdjacentFaces2() as object[]; if (adj != null) df = adj.OfType<IFace2>().FirstOrDefault(); } catch { }
                    }
                    if (df == null && bCtl[i] != "contact")
                        return WriteOutcome.Fail("INVALID_PARAMETER", $"boundary[{i}] is not a model edge with an adjacent face, so it cannot be {bCtl[i]} (SolidWorks: sketch boundaries must be contact). Use contact for it or give direction_faces.");
                    dirFaces.Add(df);
                }
                int[] ctlVals = bCtl.Select(c => c == "tangent" ? vTangent : c == "curvature" ? vCurv : vContact).ToArray();
                // Runtime finding 18.11.2026: after a fill feature is built (and deleted again) the cached
                // edge/face COM pointers are DISCONNECTED (RPC_E_DISCONNECTED). Keep persistent references
                // and re-resolve them before every route and before the quality gate.
                var bIds = PersistIds(doc, bObjs); var dIds = PersistIds(doc, dirFaces); var cIds = PersistIds(doc, cObjs);
                // Target = the continuity tool's G1 default (0.1 deg); accept = a usable patch below target
                // (reported as such). Runtime 18.11.2026: tangent best via route 2 (0.34 deg), curvature via
                // route 3 (0.016 deg, G2) — the best route depends on the control type, so all are tried.
                double tolDeg = PD(p, "tangent_tol_deg", 0.1);
                double acceptDeg = Math.Max(tolDeg, PD(p, "accept_deg", 1.0));
                var namesBefore = new HashSet<string>();
                for (var tf = doc.FirstFeature() as IFeature; tf != null; tf = tf.GetNextFeature() as IFeature) try { namesBefore.Add(tf.Name); } catch { }
                var attempts = new JArray();
                double bestAngle = double.MaxValue; string bestRoute = null;

                // Runtime finding 14.11.2026: boundary marks 257/513 COMBINED with the arrays froze SOLIDWORKS —
                // every route below uses either arrays (mark 1) or marks (null arrays), never both.
                WriteOutcome RunRoutes(string[] routes, double gateDeg, bool belowTarget)
                {
                foreach (string route in routes)
                {
                    var att = new JObject { ["route"] = route }; attempts.Add(att);
                    doc.ClearSelection2(true);
                    bObjs = Resolve(doc, bIds, bObjs); dirFaces = Resolve(doc, dIds, dirFaces); cObjs = Resolve(doc, cIds, cObjs);
                    IFeature f = null;
                    try
                    {
                        if (route == "arrays_with_direction_faces")
                        {
                            SelectObjects(doc, bObjs, 1); SelectObjects(doc, cObjs, 4, true);
                            f = doc.FeatureManager.InsertFillSurface2(res, opts, bObjs.ToArray(), ctlVals, dirFaces.ToArray(), cObjs.Count > 0 ? cObjs.ToArray() : null) as IFeature;
                        }
                        else if (route == "contact_then_set_curvature_control")
                        {
                            SelectObjects(doc, bObjs, 1); SelectObjects(doc, cObjs, 4, true);
                            f = doc.FeatureManager.InsertFillSurface2(res, opts, bObjs.ToArray(), bObjs.Select(o => vContact).ToArray(), null, cObjs.Count > 0 ? cObjs.ToArray() : null) as IFeature;
                            if (f == null) f = NewFeatureOfType(doc, namesBefore, "FillRefSurface");
                            if (f != null)
                            {
                                var fd = f.GetDefinition() as IFillSurfaceFeatureData;
                                if (fd == null) { att["result"] = "no IFillSurfaceFeatureData"; }
                                else if (!fd.AccessSelections(doc, null)) { att["result"] = "AccessSelections false"; }
                                else
                                {
                                    object dummy = null;
                                    var ents = fd.GetPatchBoundary(out dummy) as object[];
                                    int set = 0;
                                    if (ents != null)
                                        for (int i = 0; i < ents.Length; i++)
                                        {
                                            int want = i < ctlVals.Length ? ctlVals[i] : ctlVals[ctlVals.Length - 1];
                                            if (want != vContact && fd.SetCurvatureControl(ents[i], want, false)) set++;
                                        }
                                    bool mod = f.ModifyDefinition(fd, doc, null);
                                    if (!mod) try { fd.ReleaseSelectionAccess(); } catch { }
                                    att["boundaries_read"] = ents?.Length ?? 0; att["controls_set"] = set; att["modify_definition"] = mod;
                                }
                            }
                        }
                        else
                        {
                            for (int i = 0; i < bObjs.Count; i++)
                            {
                                int mark = bCtl[i] == "tangent" ? 513 : bCtl[i] == "curvature" ? 1025 : 257;
                                var se = bObjs[i] as IEntity;
                                if (se != null) se.Select4(i > 0, MakeSelectData(doc, mark));
                            }
                            SelectObjects(doc, cObjs, 4, true);
                            f = doc.FeatureManager.InsertFillSurface2(res, opts, null, null, null, null) as IFeature;
                        }
                    }
                    catch (Exception ex) { att["error"] = ex.Message; }
                    if (f == null) f = NewFeatureOfType(doc, namesBefore, "FillRefSurface");
                    if (f == null) { if (att["result"] == null) att["result"] = "no feature"; continue; }
                    bObjs = Resolve(doc, bIds, bObjs); dirFaces = Resolve(doc, dIds, dirFaces);

                    // 3) quality gate: the angle between the patch and its direction face along every
                    //    tangent/curvature boundary (sampled normals). Quality decides, not the API return.
                    double worst = 0; int samples = 0;
                    try {
                    object[] ff = null; try { ff = f.GetFaces() as object[]; } catch { }
                    var patch = ff?.OfType<IFace2>().ToList() ?? new List<IFace2>();
                    for (int i = 0; i < bObjs.Count; i++)
                    {
                        if (bCtl[i] == "contact" || !(bObjs[i] is IEdge be2) || dirFaces[i] == null) continue;
                        foreach (var smp in EdgeSamples(be2, 24))
                        {
                            var pt = smp[0];
                            var n1 = FaceNormalAt((IFace2)dirFaces[i], ClosestOnFace((IFace2)dirFaces[i], pt) ?? pt);
                            IFace2 pf = null; double[] pq = null; double bestD = double.MaxValue;
                            foreach (var pfc in patch) { var q = ClosestOnFace(pfc, pt); if (q == null) continue; double d = Len(Sub(q, pt)); if (d < bestD) { bestD = d; pf = pfc; pq = q; } }
                            if (n1 == null || pf == null) continue;
                            var n2 = FaceNormalAt(pf, pq);
                            if (n2 == null) continue;
                            double dot = Math.Min(1, Math.Abs(n1[0] * n2[0] + n1[1] * n2[1] + n1[2] * n2[2]));
                            worst = Math.Max(worst, Math.Acos(dot) * 180 / Math.PI); samples++;
                        }
                    }
                    } catch (Exception gx) { att["gate_error"] = gx.Message; }
                    att["feature"] = f.Name; att["boundary_max_angle_deg"] = Math.Round(worst, 3); att["samples"] = samples;
                    bool pass;
                    att["result"] = samples == 0 ? "could not measure — deleted" : worst <= gateDeg ? "within tolerance" : $"patch built, {Math.Round(worst, 3)} deg > {gateDeg} deg — deleted";
                    pass = samples > 0 && worst <= gateDeg;
                    if (pass)
                    {
                        var ex = new JObject { ["route"] = route, ["boundary_max_angle_deg"] = Math.Round(worst, 3), ["tangent_tol_deg"] = tolDeg, ["attempts"] = attempts, ["options"] = opts };
                        if (belowTarget) { ex["below_target"] = true; ex["note"] = $"no route reached the {tolDeg} deg target; the best patch ({Math.Round(worst, 3)} deg) was rebuilt and kept (accept_deg {acceptDeg}). Try curvature control or check the boundary."; att["result"] = "best route rebuilt (below target)"; }
                        return new WriteOutcome { Feature = f, MinSheetBodyDelta = merge ? (int?)null : 1, RequireFaceChange = merge, Extra = ex };
                    }
                    if (worst < bestAngle && samples > 0) { bestAngle = worst; bestRoute = route; }
                    try { doc.ClearSelection2(true); if (f.Select2(false, 0)) doc.Extension.DeleteSelection2(0); doc.ForceRebuild3(false); } catch { }
                    namesBefore.Remove(f.Name);
                }
                return null;
                }

                // Route order from the 18.11.2026 runtime results (precise first, the rest stay as fallbacks):
                // curvature -> selection marks (0.016 deg, G2); tangent -> SetCurvatureControl (0.34 deg).
                string[] order = bCtl.Any(c => c == "curvature")
                    ? new[] { "selection_marks", "contact_then_set_curvature_control", "arrays_with_direction_faces" }
                    : new[] { "contact_then_set_curvature_control", "selection_marks", "arrays_with_direction_faces" };
                var won = RunRoutes(order, tolDeg, false);
                if (won != null) return won;
                if (bestRoute != null && bestAngle <= acceptDeg)
                {
                    won = RunRoutes(new[] { bestRoute }, acceptDeg, true);
                    if (won != null) return won;
                }
                doc.ClearSelection2(true);
                return WriteOutcome.Fail("CONTINUITY_NOT_REACHED",
                    $"fill_surface: no documented route produced a patch within {tolDeg} deg of its direction faces (best {(bestRoute == null ? "n/a" : bestAngle.ToString("0.###") + " deg via " + bestRoute)}). " +
                    "Contact fill still works; for tangency check that each boundary is a MODEL edge whose adjacent face is the one to blend into (direction_faces). attempts=" + attempts.ToString(Newtonsoft.Json.Formatting.None));
            });
        }

        private static object[] PersistIds(IModelDoc2 doc, List<object> objs)
        {
            var ids = new object[objs.Count];
            for (int i = 0; i < objs.Count; i++) { if (objs[i] == null) continue; try { ids[i] = doc.Extension.GetPersistReference3(objs[i]); } catch { } }
            return ids;
        }

        private static List<object> Resolve(IModelDoc2 doc, object[] ids, List<object> fallback)
        {
            var r = new List<object>(fallback.Count);
            for (int i = 0; i < fallback.Count; i++)
            {
                object o = null;
                if (i < ids.Length && ids[i] != null) { try { int e; o = doc.Extension.GetObjectByPersistReference3(ids[i], out e); } catch { } }
                r.Add(o ?? fallback[i]);
            }
            return r;
        }

        private static void SelectObjects(IModelDoc2 doc, List<object> objs, int mark, bool append = false)
        {
            for (int i = 0; i < objs.Count; i++)
                if (objs[i] is IEntity e) e.Select4(append || i > 0, MakeSelectData(doc, mark));
        }

        private static SelectData MakeSelectData(IModelDoc2 doc, int mark)
        {
            var sd = (doc.SelectionManager as ISelectionMgr).CreateSelectData() as SelectData;
            if (sd != null) sd.Mark = mark;
            return sd;
        }

        private static IFeature NewFeatureOfType(IModelDoc2 doc, HashSet<string> namesBefore, string typeName)
        {
            IFeature found = null;
            try
            {
                for (var tf = doc.FirstFeature() as IFeature; tf != null; tf = tf.GetNextFeature() as IFeature)
                    if (!namesBefore.Contains(tf.Name) && tf.GetTypeName2() == typeName) found = tf;
            }
            catch { }
            return found;
        }

        // =========================================================================================
        // trim_surface — per the official trim examples: trim tool(s) selected with MARK 0, then
        // PreTrimSurface(mutual, splitSystem=TRUE, splitLinear, removePicked), then the pieces selected by a
        // point with SelectByID2("", "SURFACEBODY", x, y, z, append=true, mark 0), then PostTrimSurface.
        // =========================================================================================
        public ExecutionResponse TrimSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "trim_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                string mode = (PS(p, "mode") ?? "standard").ToLowerInvariant();
                bool mutual = mode == "mutual";
                var tools = PA(p, "trim_tools");
                if (tools == null || tools.Count < 1) return WriteOutcome.Fail("MISSING_PARAMETER", "trim_surface requires 'trim_tools' (standard: plane/surface/sketch; mutual: the surfaces to trim against each other).");
                var pieces = PA(p, "pieces");
                if (pieces == null || pieces.Count < 1)
                    return WriteOutcome.Fail("MISSING_PARAMETER", "trim_surface requires 'pieces': points {\"x\",\"y\",\"z\"} (meters) on the regions to keep (or remove), or {\"face\":n} to use a point of face n.");
                // Resolve piece points BEFORE PreTrimSurface (face indices refer to the current topology).
                var pts = new List<double[]>();
                foreach (var pc in pieces.OfType<JObject>())
                {
                    int fi = PI(pc, "face", -1);
                    if (fi >= 0)
                    {
                        if (fi >= topo.Faces.Count) return WriteOutcome.Fail("INVALID_PARAMETER", $"pieces: face {fi} out of range.");
                        var pt = PointOnFace(topo.Faces[fi] as IFace2, PD(pc, "x", double.NaN), PD(pc, "y", double.NaN), PD(pc, "z", double.NaN));
                        if (pt == null) return WriteOutcome.Fail("INVALID_PARAMETER", $"pieces: could not compute a point on face {fi}.");
                        pts.Add(pt);
                    }
                    else pts.Add(new[] { PD(pc, "x", 0), PD(pc, "y", 0), PD(pc, "z", 0) });
                }
                var fm = doc.FeatureManager;
                bool removePicked = (PS(p, "pick_action") ?? "keep").ToLowerInvariant() == "remove";
                double areaBefore = TotalArea(topo);
                // Runtime findings 17.11.2026: which piece-pick works depends on the view, the surface orientation
                // and the split mode — one fixed route either built nothing or built a trim that kept everything.
                // So the tool tries a short list of documented routes and keeps the FIRST one whose feature really
                // changes the surface area; every unproductive feature is deleted before the next attempt.
                // FeatureManager.SolidForTrim is false for a plain surface trim (official example).
                var strategies = new List<(string pick, int selType, bool split)>
                {
                    ("ray_normal", 75, PB(p, "split_system", true)),
                    ("select_by_id", 0, PB(p, "split_system", true)),
                    ("ray_normal", 2, PB(p, "split_system", true)),
                    ("ray_normal", 75, !PB(p, "split_system", true)),
                    ("select_by_id", 0, !PB(p, "split_system", true)),
                };
                string pieceType = PS(p, "piece_select_type") ?? "SURFACEBODY";
                int pieceMark = PI(p, "piece_mark", 0);
                var attempts = new JArray();
                var namesBefore = new HashSet<string>();
                for (var tf = doc.FirstFeature() as IFeature; tf != null; tf = tf.GetNextFeature() as IFeature) try { namesBefore.Add(tf.Name); } catch { }
                foreach (var st in strategies)
                {
                    doc.ClearSelection2(true);
                    first = true;
                    if ((err = SelectGroup(doc, topo, tools, PI(p, "tool_mark", 0), ref first, "trim_tools")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                    try { fm.SolidForTrim = PB(p, "solid_result", false); } catch { }
                    bool ok = fm.PreTrimSurface(mutual, st.split, PB(p, "split_linear", false), removePicked);
                    var att = new JObject { ["pick"] = st.pick, ["sel_type"] = st.selType, ["split_system"] = st.split, ["pre_trim"] = ok };
                    attempts.Add(att);
                    if (!ok) { att["result"] = "PreTrimSurface false"; continue; }
                    bool allSel = true;
                    for (int k = 0; k < pts.Count && allSel; k++)
                    {
                        var q = pts[k]; bool sel = false;
                        if (st.pick == "ray_normal")
                        {
                            var dl = new List<double[]>();
                            if (q.Length >= 6) { dl.Add(new[] { -q[3], -q[4], -q[5] }); dl.Add(new[] { q[3], q[4], q[5] }); }
                            dl.Add(new[]{0,0,1.0}); dl.Add(new[]{0,0,-1.0}); dl.Add(new[]{0,1.0,0}); dl.Add(new[]{0,-1.0,0}); dl.Add(new[]{1.0,0,0}); dl.Add(new[]{-1.0,0,0});
                            const double eps = 1e-3;
                            foreach (var dv in dl)
                                if (doc.Extension.SelectByRay(q[0] - dv[0] * eps, q[1] - dv[1] * eps, q[2] - dv[2] * eps, dv[0], dv[1], dv[2], eps, st.selType, true, pieceMark, 0)) { sel = true; break; }
                        }
                        else sel = doc.Extension.SelectByID2("", pieceType, q[0], q[1], q[2], true, pieceMark, null, 0);
                        allSel &= sel;
                    }
                    if (!allSel)
                    {
                        att["result"] = "piece not selected";
                        try { fm.PostTrimSurface(false); } catch { }
                        // a half session may still have produced a feature — clear it below
                    }
                    IFeature f = null;
                    if (allSel) { try { f = fm.PostTrimSurface(PB(p, "knit_result", false)) as IFeature; } catch (Exception ex) { att["result"] = "PostTrimSurface threw: " + ex.Message; } }
                    // Runtime finding 17.11.2026: PostTrimSurface can return null although the trim feature IS
                    // in the tree — look for a new TrimRefSurface feature before concluding "no feature".
                    if (f == null)
                    {
                        try
                        {
                            for (var tf = doc.FirstFeature() as IFeature; tf != null; tf = tf.GetNextFeature() as IFeature)
                                if (!namesBefore.Contains(tf.Name) && tf.GetTypeName2() == "TrimRefSurface") f = tf;
                        }
                        catch { }
                        if (f != null) att["feature_found_in_tree"] = f.Name;
                    }
                    if (f == null)
                    {
                        // A session closed without a feature can still leave one in the tree in rare cases: look.
                        if (att["result"] == null) att["result"] = "no feature";
                        continue;
                    }
                    try { doc.ForceRebuild3(false); } catch { }
                    double areaAfter = TotalArea(EnumerateTopology(doc));
                    att["area_mm2_before"] = Math.Round(areaBefore * 1e6, 3); att["area_mm2_after"] = Math.Round(areaAfter * 1e6, 3);
                    if (Math.Abs(areaAfter - areaBefore) > Math.Max(1e-9, 1e-7 * areaBefore))
                    {
                        att["result"] = "trimmed";
                        return new WriteOutcome { Feature = f, RequireFaceChange = true, Extra = new JObject { ["piece_points"] = JArray.FromObject(pts), ["route"] = att, ["attempts"] = attempts } };
                    }
                    att["result"] = "feature built but area unchanged — deleted";
                    try { doc.ClearSelection2(true); if (f.Select2(false, 0)) doc.Extension.DeleteSelection2(0); doc.ForceRebuild3(false); } catch { }
                }
                doc.ClearSelection2(true);
                return WriteOutcome.Fail("FEATURE_NOT_CREATED", "trim_surface: no documented trim route produced a real trim Check that the trim tool fully crosses the surface and that each piece point lies on the region to keep/remove. attempts=" + attempts.ToString(Newtonsoft.Json.Formatting.None));
            });
        }

        // A point that lies on the face: the closest point to (x,y,z) when given, else to the face's box centre.
        internal static double[] PointOnFace(IFace2 face, double x, double y, double z)
        {
            if (face == null) return null;
            try
            {
                if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(z))
                {
                    var box = face.GetBox() as double[];
                    if (box == null || box.Length < 6) return null;
                    x = (box[0] + box[3]) / 2; y = (box[1] + box[4]) / 2; z = (box[2] + box[5]) / 2;
                }
                var cp = face.GetClosestPointOn(x, y, z) as double[];
                if (cp == null || cp.Length < 3) return null;
                // Also return the surface normal there (ISurface.EvaluateAtPoint: point, normal, ...), so the
                // piece pick can shoot its ray ALONG the normal instead of tangentially through the sheet.
                try
                {
                    var surf = face.GetSurface() as ISurface;
                    var ev = surf?.EvaluateAtPoint(cp[0], cp[1], cp[2]) as double[];
                    // EvaluateAtPoint returns the NORMAL first (indices 0..2) — fixed 18.11.2026 (was 3..5).
                    if (ev != null && ev.Length >= 3)
                    {
                        double n = Math.Sqrt(ev[0] * ev[0] + ev[1] * ev[1] + ev[2] * ev[2]);
                        if (n > 1e-12) return new[] { cp[0], cp[1], cp[2], ev[0] / n, ev[1] / n, ev[2] / n };
                    }
                }
                catch { }
                return new[] { cp[0], cp[1], cp[2] };
            }
            catch { return null; }
        }

        // =========================================================================================
        // extend_surface
        // =========================================================================================
        public ExecutionResponse ExtendSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "extend_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var targets = PA(p, "targets");
                if (targets == null) return WriteOutcome.Fail("MISSING_PARAMETER", "extend_surface requires 'targets' (open edges or faces of a surface body).");
                if ((err = SelectGroup(doc, topo, targets, 0, ref first, "targets")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                string ec = (PS(p, "end_condition") ?? "distance").ToLowerInvariant();
                int cond = ec == "up_to_point" ? SwLit.ExtendUpToPoint : ec == "up_to_surface" ? SwLit.ExtendUpToSurface : SwLit.ExtendDistance;
                var upTo = PA(p, "up_to");
                if (cond != SwLit.ExtendDistance)
                {
                    if (upTo == null) return WriteOutcome.Fail("MISSING_PARAMETER", "up_to_point / up_to_surface requires 'up_to'.");
                    if ((err = SelectGroup(doc, topo, upTo, PI(p, "up_to_mark", 1), ref first, "up_to")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                }
                double dist = PD(p, "distance", 0);
                if (cond == SwLit.ExtendDistance && dist <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", "extend_surface distance must be > 0 (meters).");
                bool linear = (PS(p, "extension_type") ?? "same_surface").ToLowerInvariant() == "linear";
                doc.InsertExtendSurface(linear, cond, dist);
                return new WriteOutcome { RequireFaceChange = false };
            });
        }

        // =========================================================================================
        // untrim_surface
        // =========================================================================================
        public ExecutionResponse UntrimSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "untrim_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var targets = PA(p, "targets");
                if (targets == null) return WriteOutcome.Fail("MISSING_PARAMETER", "untrim_surface requires 'targets' (a face, or edges of a face).");
                if ((err = SelectGroup(doc, topo, targets, PI(p, "target_mark", 0), ref first, "targets")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                // Enums are swFaceUntrimType_e / swEdgeUntrimType_e (the offline tags used wrong names, so the
                // compiled values were never verified). The UI options are: face -> All / Internal / External
                // edges; edge -> Extend edges / Connect endpoints. Values are resolved from the installed swconst.
                string ft = (PS(p, "face_untrim") ?? "all_edges").ToLowerInvariant();
                string et = (PS(p, "edge_untrim") ?? "extend").ToLowerInvariant();
                int fv = ft.StartsWith("internal") ? SwEnum.GetLike("FaceUntrimType", SwLit.UntrimInternalEdges, "Internal", "Inner")
                       : ft.StartsWith("external") ? SwEnum.GetLike("FaceUntrimType", SwLit.UntrimExternalEdges, "External", "Outer")
                       : SwEnum.GetLike("FaceUntrimType", SwLit.UntrimAllEdges, "All");
                int ev = et == "connect" || et == "linear" ? SwEnum.GetLike("EdgeUntrimType", SwLit.UntrimEdgeConnect, "Connect", "Linear")
                       : SwEnum.GetLike("EdgeUntrimType", SwLit.UntrimEdgeExtend, "Extend", "Natural");
                if (PI(p, "face_untrim_raw", -1) >= 0) fv = PI(p, "face_untrim_raw", 0);
                if (PI(p, "edge_untrim_raw", -1) >= 0) ev = PI(p, "edge_untrim_raw", 0);
                bool merge = PB(p, "merge", true);
                var smU = doc.SelectionManager as ISelectionMgr;
                var tObjs = new List<object>();
                for (int k = 1; k <= SelectedCount(doc); k++) { var o = smU.GetSelectedObject6(k, -1); if (o != null) tObjs.Add(o); }
                var tIds = PersistIds(doc, tObjs);
                double areaBefore = TotalArea(topo);
                // Route ladder (18.11.2026): native Untrim (requested mark, then mark 1); success = a healthy
                // feature that CHANGES the surface area. Otherwise, for a face target with all/internal edges,
                // the kernel rebuilds the face's own surface over its full UV box (= the untrimmed face) as a
                // new body feature; the trimmed original is kept (hide/delete it with body_ops).
                var attemptsU = new JArray();
                var beforeU = FeatureNames(doc);
                int mark0 = PI(p, "target_mark", 0);
                foreach (var route in new[] { "native", "native_mark1", "kernel_surface" })
                {
                    var att = new JObject { ["route"] = route }; attemptsU.Add(att);
                    tObjs = Resolve(doc, tIds, tObjs);
                    IFeature fu = null;
                    try
                    {
                        if (route == "kernel_surface")
                        {
                            if (ft.StartsWith("external")) { att["result"] = "kernel route covers all/internal edges only"; continue; }
                            fu = UntrimViaSurface(doc, tObjs.OfType<IFace2>().FirstOrDefault(), att);
                        }
                        else
                        {
                            doc.ClearSelection2(true);
                            SelectObjects(doc, tObjs, route == "native" ? mark0 : 1);
                            fu = doc.FeatureManager.InsertUntrimSurface2(fv, ev, PD(p, "distance", 0.15), merge, !merge && PB(p, "trim_opposite", false)) as IFeature;
                        }
                    }
                    catch (Exception ex) { att["error"] = ex.Message; }
                    if (fu == null) fu = LastNewFeature(doc, beforeU);
                    if (fu == null) { if (att["result"] == null) att["result"] = "no feature"; continue; }
                    double areaAfter = TotalArea(EnumerateTopology(doc));
                    att["area_mm2_before"] = Math.Round(areaBefore * 1e6, 2); att["area_mm2_after"] = Math.Round(areaAfter * 1e6, 2);
                    bool changed = Math.Abs(areaAfter - areaBefore) > Math.Max(1e-9, 1e-7 * areaBefore);
                    if (!FeatureHealthy(fu) || !changed)
                    {
                        att["result"] = !FeatureHealthy(fu) ? "rebuild error — deleted" : "feature built but nothing changed — deleted";
                        DeleteFeatureSafe(doc, fu); beforeU = FeatureNames(doc); continue;
                    }
                    att["result"] = "untrimmed"; att["feature"] = fu.Name;
                    var exU = new JObject { ["route"] = route, ["face_untrim_value"] = fv, ["edge_untrim_value"] = ev, ["attempts"] = attemptsU };
                    if (route == "kernel_surface") exU["note"] = "new body = the face's underlying surface over its full UV box (untrimmed); the trimmed original body is kept — hide or delete it with body_ops";
                    return new WriteOutcome { Feature = fu, RequireFaceChange = false, MinSheetBodyDelta = route == "kernel_surface" ? 1 : merge ? (int?)null : 1, Extra = exU };
                }
                return WriteOutcome.Fail("FEATURE_NOT_CREATED", "untrim_surface: no route changed the surface (native untrim twice, kernel surface). attempts=" + attemptsU.ToString(Newtonsoft.Json.Formatting.None));
            });
        }

        // =========================================================================================
        // knit_surface — InsertSewRefSurface, bodies/faces mark 1
        // =========================================================================================
        public ExecutionResponse KnitSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "knit_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var items = PA(p, "surfaces");
                if (items == null || items.Count < 1) return WriteOutcome.Fail("MISSING_PARAMETER", "knit_surface requires 'surfaces' (sheet bodies or faces to knit).");
                if ((err = SelectGroup(doc, topo, items, 1, ref first, "surfaces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                double tol = PD(p, "tolerance", 0.0000025);   // 0.0025 mm — SolidWorks UI default
                if (tol < 1e-7 || tol > 1e-4) return WriteOutcome.Fail("INVALID_PARAMETER", "knit tolerance must be 0.0001..0.1 mm (1e-7..1e-4 m).");
                bool trySolid = PB(p, "try_form_solid", false);
                double gapMax = PD(p, "gap_max", 0);
                int solidsBefore = topo.Bodies.Count(b => b.Kind == "solid");
                var f = doc.FeatureManager.InsertSewRefSurface(gapMax > 0, trySolid, PB(p, "merge_entities", true), tol, gapMax);
                var extra = new JObject();
                if (trySolid && f != null)
                {
                    // Runtime finding (SW 2026, 14.11.2026): TryToFormSolid=true knitted a fully closed sheet
                    // (0 open edges) but did NOT convert it to a solid. When that happens, form the solid the way
                    // the SolidWorks UI does for closed surface sets: Thicken with "create solid from enclosed volume".
                    if (SolidCount(doc) <= solidsBefore && PB(p, "solid_fallback", true))
                    {
                        doc.ClearSelection2(true);
                        bool sel = f.Select2(false, 1);
                        var th = sel ? doc.FeatureManager.FeatureBossThicken(0, SwLit.ThickenSide1, 0, true, true, true, true) : null;
                        extra["solid_fallback"] = th != null ? $"knit gave a closed sheet only; solid formed by Thicken (fill volume) '{th.Name}'"
                                                             : "knit gave no solid and the Thicken fallback failed (the sheet is probably not closed)";
                    }
                }
                bool requireSolid = trySolid && PB(p, "require_solid", true);
                return new WriteOutcome { Feature = f, MinSolidBodyDelta = requireSolid ? (int?)1 : null, Extra = extra };
            });
        }

        // =========================================================================================
        // edit_face — delete | delete_patch | delete_fill | replace | move_offset | move_translate | intersect
        // =========================================================================================
        public ExecutionResponse EditFace(ToolRequest request)
        {
            return RunSurfaceWrite(request, "edit_face", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                string op = (PS(p, "operation") ?? "").ToLowerInvariant();
                var faces = PA(p, "faces");
                switch (op)
                {
                    case "delete":
                    case "delete_patch":
                    case "delete_fill":
                    {
                        if (faces == null) return WriteOutcome.Fail("MISSING_PARAMETER", "delete requires 'faces'.");
                        if ((err = SelectGroup(doc, topo, faces, 0, ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        int opt = op == "delete_patch" ? SwLit.DeleteFacePatch : op == "delete_fill" ? SwLit.DeleteFaceFill : SwLit.DeleteFaceDelete;
                        if (!doc.Extension.InsertDeleteFace(opt)) return WriteOutcome.Fail("API_REJECTED", "InsertDeleteFace returned false.");
                        return new WriteOutcome { RequireFaceChange = true };
                    }
                    case "replace":
                    {
                        var repl = PA(p, "replacement");
                        if (faces == null || repl == null) return WriteOutcome.Fail("MISSING_PARAMETER", "replace requires 'faces' (targets, mark 1) and 'replacement' (surface body/face, mark 2).");
                        if ((err = SelectGroup(doc, topo, faces, 1, ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if ((err = SelectGroup(doc, topo, repl, 2, ref first, "replacement")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        doc.InsertFeatureReplaceFace();
                        return new WriteOutcome { RequireFaceChange = false };
                    }
                    case "move_offset":
                    case "move_translate":
                    {
                        if (faces == null) return WriteOutcome.Fail("MISSING_PARAMETER", "move requires 'faces'.");
                        if ((err = SelectGroup(doc, topo, faces, 0, ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if (op == "move_offset")
                        {
                            double d = PD(p, "distance", 0);
                            if (d == 0) return WriteOutcome.Fail("MISSING_PARAMETER", "move_offset requires a non-zero distance (meters).");
                            var f = doc.FeatureManager.InsertMoveFace3(SwLit.MoveFaceOffset, d < 0, 0, Math.Abs(d), null, null, SwLit.EndCondBlind, 0);
                            return new WriteOutcome { Feature = f };
                        }
                        var v = PA(p, "vector");
                        if (v == null || v.Count != 3) return WriteOutcome.Fail("MISSING_PARAMETER", "move_translate requires 'vector' [dx,dy,dz] (meters).");
                        double dx = v[0].Value<double>(), dy = v[1].Value<double>(), dz = v[2].Value<double>();
                        double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        if (len <= 0) return WriteOutcome.Fail("INVALID_PARAMETER", "vector length must be > 0.");
                        var ft = doc.FeatureManager.InsertMoveFace3(SwLit.MoveFaceTranslate, false, 0, len, new double[] { dx, dy, dz }, null, SwLit.EndCondBlind, 0);
                        return new WriteOutcome { Feature = ft };
                    }
                    case "intersect":
                    {
                        var bodies = PA(p, "bodies");
                        if (bodies == null || bodies.Count < 1) return WriteOutcome.Fail("MISSING_PARAMETER", "intersect requires 'bodies' (surfaces / planes / solids enclosing the region).");
                        if ((err = SelectGroup(doc, topo, bodies, 0, ref first, "bodies")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var fm = doc.FeatureManager;
                        object regions = fm.PreIntersect2(PB(p, "cap_planar", true), PI(p, "region_type_raw", 0));
                        if (regions == null) return WriteOutcome.Fail("API_REJECTED", "PreIntersect2 found no enclosed region.");
                        var f = fm.PostIntersect(null, PB(p, "merge", true), PB(p, "consume_surfaces", false));
                        return new WriteOutcome { Feature = f, MinSolidBodyDelta = PB(p, "merge", true) ? (int?)null : 1 };
                    }
                    default:
                        return WriteOutcome.Fail("INVALID_PARAMETER", $"edit_face operation '{op}' unknown (delete, delete_patch, delete_fill, replace, move_offset, move_translate, intersect).");
                }
            });
        }

        // =========================================================================================
        // fillet_surface — edge fillet on a surface body, or face fillet between two face sets
        // =========================================================================================
        public ExecutionResponse FilletSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "fillet_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                string mode = (PS(p, "mode") ?? "face").ToLowerInvariant();
                double r = PD(p, "radius", 0);
                if (r <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", "fillet_surface requires radius > 0 (meters).");
                int ftype;
                if (mode == "edge")
                {
                    var edges = PA(p, "edges");
                    if (edges == null) return WriteOutcome.Fail("MISSING_PARAMETER", "edge mode requires 'edges'.");
                    if ((err = SelectGroup(doc, topo, edges, 1, ref first, "edges")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                    ftype = SwLit.FilletSimple;
                }
                else
                {
                    var s1 = PA(p, "face_set1"); var s2 = PA(p, "face_set2");
                    if (s1 == null || s2 == null) return WriteOutcome.Fail("MISSING_PARAMETER", "face mode requires 'face_set1' and 'face_set2'.");
                    if ((err = SelectGroup(doc, topo, s1, PI(p, "face_set1_mark", 2), ref first, "face_set1")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                    if ((err = SelectGroup(doc, topo, s2, PI(p, "face_set2_mark", 4), ref first, "face_set2")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                    ftype = SwLit.FilletFace;
                }
                int opts = SwLit.FilletUniformRadius | (PB(p, "propagate", true) ? SwLit.FilletPropagate : 0);
                var f = doc.FeatureManager.FeatureFillet3(opts, r, 0, 0, ftype, 0, 0, null, null, null, null, null, null, null) as IFeature;
                return new WriteOutcome { Feature = f, RequireFaceChange = true };
            });
        }

        // =========================================================================================
        // split_surface — split line: project a sketch onto faces, or intersect faces with tools
        // =========================================================================================
        public ExecutionResponse SplitSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "split_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                string mode = (PS(p, "mode") ?? "project").ToLowerInvariant();
                var faces = PA(p, "faces");
                if (faces == null) return WriteOutcome.Fail("MISSING_PARAMETER", "split_surface requires 'faces' (faces to split).");
                if (mode == "project")
                {
                    var sk = SketchSpec(p) ?? PA(p, "tools");
                    if (sk == null) return WriteOutcome.Fail("MISSING_PARAMETER", "project mode requires 'sketch'.");
                    // API remarks (InsertSplitLineProject): sketch MARK 4, faces MARK 1 (verified at runtime 14.11.2026).
                    if ((err = SelectGroup(doc, topo, sk, PI(p, "tool_mark", 4), ref first, "sketch")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                    if ((err = SelectGroup(doc, topo, faces, PI(p, "face_mark", 1), ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                    doc.InsertSplitLineProject(PB(p, "single_direction", false), PB(p, "reverse", false));
                    return new WriteOutcome { RequireFaceChange = true };
                }
                if (mode == "intersect")
                {
                    var tools = PA(p, "tools");
                    if (tools == null) return WriteOutcome.Fail("MISSING_PARAMETER", "intersect mode requires 'tools' (planes / surfaces).");
                    if ((err = SelectGroup(doc, topo, tools, PI(p, "tool_mark", 1), ref first, "tools")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                    if ((err = SelectGroup(doc, topo, faces, PI(p, "face_mark", 2), ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                    // CompleteOption: swconst has no dedicated enum; swSplitLineSplitSurfaceType_e (Natural 0 /
                    // Linear 1) is the closest documented match. Override with complete_option_raw.
                    int opt = PI(p, "complete_option_raw", -1);
                    if (opt < 0) opt = SwEnum.Get("swSplitLineSplitSurfaceType_e", 0, "swSplitLineSplitSurfaceType_Natural");
                    var f = doc.FeatureManager.InsertSplitLineIntersect(opt);
                    return new WriteOutcome { Feature = f, RequireFaceChange = true };
                }
                return WriteOutcome.Fail("INVALID_PARAMETER", $"split_surface mode '{mode}' unknown (project, intersect).");
            });
        }

        internal static int SolidCount(IModelDoc2 doc)
        {
            try { var b = (doc as IPartDoc)?.GetBodies2(SwLit.SolidBody, true) as object[]; return b?.Length ?? 0; }
            catch { return 0; }
        }

        // =========================================================================================
        // thicken_surface — FeatureBossThicken
        // =========================================================================================
        public ExecutionResponse ThickenSurface(ToolRequest request)
        {
            return RunSurfaceWrite(request, "thicken_surface", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var target = PA(p, "surface");
                if (target == null) return WriteOutcome.Fail("MISSING_PARAMETER", "thicken_surface requires 'surface' (a sheet body, its feature, or a face).");
                // Runtime finding (SW 2026, 14.11.2026) + official "Thicken Surface and Generate Boss" example:
                // FeatureBossThicken needs the surface selected with MARK 1 (mark 0 -> no feature, no error).
                if ((err = SelectGroup(doc, topo, target, 1, ref first, "surface")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                bool fill = PB(p, "fill_volume", false);
                double t = PD(p, "thickness", 0);
                if (!fill && t <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", "thicken_surface requires thickness > 0 (meters) unless fill_volume=true.");
                string dir = (PS(p, "direction") ?? "side1").ToLowerInvariant();
                int d = dir == "side2" ? SwLit.ThickenSide2 : dir == "both" ? SwLit.ThickenBoth : SwLit.ThickenSide1;
                bool merge = PB(p, "merge", true);
                int solidsBefore = topo.Bodies.Count(b => b.Kind == "solid");
                var f = doc.FeatureManager.FeatureBossThicken(t, d, 0, fill, merge, true, true);
                // Post-condition: a new solid when there was none to merge into (or merge=false); otherwise the
                // existing solid's topology must change. The old rule "faces/edges must change" rejected a
                // correct fill_volume result (closed sheet -> solid with the same face count, 14.11.2026).
                bool expectNewSolid = !merge || solidsBefore == 0;
                return new WriteOutcome { Feature = f, MinSolidBodyDelta = expectNewSolid ? (int?)1 : null, RequireFaceChange = !expectNewSolid };
            });
        }
    }
}
