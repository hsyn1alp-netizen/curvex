// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// Curve engine: create_curve (3D splines, equation splines, curve-through-XYZ, projected, composite,
// helix, intersection curves) and modify_spline (inspect + handle/point/weight editing).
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
        // create_curve
        // =========================================================================================
        public ExecutionResponse CreateCurve(ToolRequest request)
        {
            return RunSurfaceWrite(request, "create_curve", true, (doc, p, topo) =>
            {
                string type = (PS(p, "type") ?? "").ToLowerInvariant();
                bool first = true; string err;
                switch (type)
                {
                    case "spline_3d":
                    case "equation_spline_3d":
                    {
                        var sm = doc.SketchManager;
                        sm.Insert3DSketch(true);
                        var sketch = sm.ActiveSketch;
                        if (sketch == null) return WriteOutcome.Fail("SKETCH_CREATION_FAILED", "Insert3DSketch did not open a 3D sketch.");
                        string segName = null;
                        bool prevAdd = sm.AddToDB;
                        sm.AddToDB = true;   // exact coordinates — no inference snapping (ADR-042 in the original)
                        try
                        {
                            if (type == "spline_3d")
                            {
                                var pts = PA(p, "points");
                                if (pts == null || pts.Count < 6 || pts.Count % 3 != 0)
                                { sm.Insert3DSketch(true); return WriteOutcome.Fail("MISSING_PARAMETER", "spline_3d requires 'points' = flat [x1,y1,z1,x2,y2,z2,...] (>= 2 points, meters)."); }
                                var pd = pts.Select(t => t.Value<double>()).ToArray();
                                if (PB(p, "closed", false))
                                {
                                    var l = pd.ToList(); l.AddRange(new[] { pd[0], pd[1], pd[2] }); pd = l.ToArray();
                                }
                                var seg = sm.CreateSpline2(pd, PB(p, "natural_ends", false)) as ISketchSegment;
                                if (seg == null) { sm.Insert3DSketch(true); return WriteOutcome.Fail("API_REJECTED", "CreateSpline2 returned null."); }
                                segName = seg.GetName();
                            }
                            else
                            {
                                string x = PS(p, "x_expression"), y = PS(p, "y_expression"), z = PS(p, "z_expression");
                                if (string.IsNullOrEmpty(x) || string.IsNullOrEmpty(y) || string.IsNullOrEmpty(z))
                                { sm.Insert3DSketch(true); return WriteOutcome.Fail("MISSING_PARAMETER", "equation_spline_3d requires x_expression, y_expression, z_expression in parameter t, plus t_start / t_end."); }
                                var spl = sm.CreateEquationSpline2(x, y, z, PS(p, "t_start") ?? "0", PS(p, "t_end") ?? "1", false, 0, 0, 0,
                                    PB(p, "lock_start", false), PB(p, "lock_end", false));
                                if (spl == null) { sm.Insert3DSketch(true); return WriteOutcome.Fail("API_REJECTED", "CreateEquationSpline2 returned null (invalid expression or range?)."); }
                                segName = (spl as ISketchSegment)?.GetName();
                            }
                        }
                        finally { sm.AddToDB = prevAdd; }
                        string skName = (sketch as IFeature)?.Name;
                        sm.Insert3DSketch(true);   // close the 3D sketch so the curve is usable by features
                        doc.EditRebuild3();
                        return new WriteOutcome
                        {
                            Extra = new JObject { ["sketch"] = skName, ["segment"] = segName, ["segment_ref"] = segName != null && skName != null ? segName + "@" + skName : null }
                        };
                    }
                    case "xyz_points":
                    {
                        var pts = PA(p, "points");
                        if (pts == null || pts.Count < 6 || pts.Count % 3 != 0)
                            return WriteOutcome.Fail("MISSING_PARAMETER", "xyz_points requires 'points' = flat [x1,y1,z1,...] (>= 2 points, meters).");
                        doc.InsertCurveFileBegin();
                        for (int i = 0; i < pts.Count; i += 3)
                            if (!doc.InsertCurveFilePoint(pts[i].Value<double>(), pts[i + 1].Value<double>(), pts[i + 2].Value<double>()))
                            { doc.InsertCurveFileEnd(); return WriteOutcome.Fail("API_REJECTED", $"InsertCurveFilePoint rejected point {i / 3}."); }
                        if (!doc.InsertCurveFileEnd()) return WriteOutcome.Fail("API_REJECTED", "InsertCurveFileEnd returned false.");
                        return new WriteOutcome();
                    }
                    case "projected":
                    {
                        var sk = SketchSpec(p);
                        var onto = PA(p, "onto");
                        if (sk == null || onto == null) return WriteOutcome.Fail("MISSING_PARAMETER", "projected requires 'sketch' and 'onto' (faces, or a second sketch for sketch-on-sketch).");
                        if ((err = SelectGroup(doc, topo, sk, PI(p, "sketch_mark", 0), ref first, "sketch")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if ((err = SelectGroup(doc, topo, onto, PI(p, "onto_mark", 0), ref first, "onto")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var f = doc.InsertProjectedSketch2(PB(p, "reverse", false) ? 1 : 0) as IFeature;
                        return new WriteOutcome { Feature = f };
                    }
                    case "composite":
                    {
                        var items = PA(p, "segments");
                        if (items == null || items.Count < 1) return WriteOutcome.Fail("MISSING_PARAMETER", "composite requires 'segments' (connected edges / sketch segments / curves).");
                        if ((err = SelectGroup(doc, topo, items, 0, ref first, "segments")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if (!doc.InsertCompositeCurve()) return WriteOutcome.Fail("API_REJECTED", "InsertCompositeCurve returned false (segments not connected end-to-end?).");
                        return new WriteOutcome();
                    }
                    case "helix":
                    {
                        var sk = SketchSpec(p);
                        if (sk == null) return WriteOutcome.Fail("MISSING_PARAMETER", "helix requires 'sketch' containing exactly one circle (the base diameter).");
                        if ((err = SelectGroup(doc, topo, sk, 0, ref first, "sketch")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        string def = (PS(p, "defined_by") ?? "height_and_pitch").ToLowerInvariant();
                        int hd = def == "pitch_and_revolution" ? SwLit.HelixPitchAndRevolution : def == "height_and_revolution" ? SwLit.HelixHeightAndRevolution
                               : def == "spiral" ? SwLit.HelixSpiral : SwLit.HelixHeightAndPitch;
                        doc.InsertHelix(PB(p, "reverse", false), PB(p, "clockwise", false), PD(p, "taper_angle", 0) != 0, PB(p, "taper_outward", false),
                            hd, PD(p, "height", 0), PD(p, "pitch", 0), PD(p, "revolutions", 0), PD(p, "taper_angle", 0), PD(p, "start_angle", 0));
                        return new WriteOutcome();
                    }
                    case "intersection":
                    {
                        var items = PA(p, "entities");
                        if (items == null || items.Count < 2) return WriteOutcome.Fail("MISSING_PARAMETER", "intersection requires 'entities' (>= 2 faces / planes / surface bodies).");
                        var sm = doc.SketchManager;
                        // Two documented orders: entities selected INSIDE the open 3D sketch, or selected first
                        // and the 3D sketch opened on the selection. Runtime finding (17.11.2026): order A gave
                        // no segments for plane x face, so order B is tried, and an empty sketch is never left.
                        int nSeg = 0; string skName = null;
                        for (int attempt = 0; attempt < 2 && nSeg == 0; attempt++)
                        {
                            first = true;
                            doc.ClearSelection2(true);
                            if (attempt == 1 && (err = SelectGroup(doc, topo, items, 0, ref first, "entities")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                            sm.Insert3DSketch(true);
                            var sketch = sm.ActiveSketch;
                            if (sketch == null) return WriteOutcome.Fail("SKETCH_CREATION_FAILED", "Insert3DSketch did not open a 3D sketch.");
                            if (attempt == 0 && (err = SelectGroup(doc, topo, items, 0, ref first, "entities")) != null) { sm.Insert3DSketch(true); return WriteOutcome.Fail("SELECTION_FAILED", err); }
                            sm.IntersectCurves();
                            object[] segs = sketch.GetSketchSegments() as object[];
                            nSeg = segs?.Length ?? 0;
                            skName = (sketch as IFeature)?.Name;
                            sm.Insert3DSketch(true);
                            if (nSeg == 0 && skName != null)
                            {
                                var f0 = FindFeatureByName(doc, skName, null);
                                if (f0 != null) { doc.ClearSelection2(true); if (f0.Select2(false, 0)) doc.Extension.DeleteSelection2(0); }
                            }
                        }
                        if (nSeg > 0) return new WriteOutcome { Extra = new JObject { ["sketch"] = skName, ["segments"] = nSeg, ["route"] = "native IntersectCurves" } };
                        // Alternative route (18.11.2026): the kernel intersects temporary bodies of the entities
                        // (IBody2.GetIntersectionEdges2) and each intersection edge is drawn in a 3D sketch.
                        var attK = new JObject { ["route"] = "kernel_intersection_edges" };
                        string skK;
                        int nK = IntersectionViaKernel(doc, topo, items, attK, out skK);
                        if (nK > 0) return new WriteOutcome { Extra = new JObject { ["sketch"] = skK, ["segments"] = nK, ["route"] = "kernel_intersection_edges",
                                                                                    ["note"] = "native IntersectCurves gave no segments; the curves were computed by the kernel and drawn as 3D-sketch splines/lines", ["kernel"] = attK } };
                        if (skK != null) { var fk = FindFeatureByName(doc, skK, null); if (fk != null) { doc.ClearSelection2(true); if (fk.Select2(false, 0)) doc.Extension.DeleteSelection2(0); } }
                        return WriteOutcome.Fail("API_REJECTED", "intersection: native IntersectCurves (2 selection orders) and the kernel route found no curve. kernel=" + attK.ToString(Newtonsoft.Json.Formatting.None));
                    }
                    default:
                        return WriteOutcome.Fail("INVALID_PARAMETER", $"create_curve type '{type}' unknown (spline_3d, equation_spline_3d, xyz_points, projected, composite, helix, intersection).");
                }
            });
        }

        // =========================================================================================
        // modify_spline — edit an existing spline in a 2D or 3D sketch
        // =========================================================================================
        public ExecutionResponse ModifySpline(ToolRequest request)
        {
            return RunSurfaceWrite(request, "modify_spline", true, (doc, p, topo) =>
            {
                string sketchName = PS(p, "sketch");
                string segName = PS(p, "segment");
                if (string.IsNullOrEmpty(sketchName) || string.IsNullOrEmpty(segName))
                    return WriteOutcome.Fail("MISSING_PARAMETER", "modify_spline requires 'sketch' (e.g. '3DSketch1') and 'segment' (e.g. 'Spline1').");
                var skFeat = FindFeatureByName(doc, sketchName, null);
                if (skFeat == null) return WriteOutcome.Fail("SKETCH_NOT_FOUND", $"Sketch '{sketchName}' not found.");
                var actions = PA(p, "actions") ?? new JArray();

                doc.ClearSelection2(true);
                if (!skFeat.Select2(false, 0)) return WriteOutcome.Fail("SELECTION_FAILED", $"could not select sketch '{sketchName}'.");
                doc.EditSketch();
                var sketch = doc.SketchManager.ActiveSketch;
                if (sketch == null) return WriteOutcome.Fail("SKETCH_EDIT_FAILED", $"EditSketch did not activate '{sketchName}'.");
                bool is3D = false;
                try { is3D = sketch.Is3D(); } catch { }

                ISketchSpline spline = null;
                object[] segs = sketch.GetSketchSegments() as object[];
                if (segs != null)
                    foreach (var o in segs)
                    {
                        var s = o as ISketchSegment;
                        if (s != null && s.GetName() == segName) { spline = s as ISketchSpline; break; }
                    }
                if (spline == null) { CloseSketch(doc, is3D); return WriteOutcome.Fail("SPLINE_NOT_FOUND", $"No spline named '{segName}' in '{sketchName}'."); }

                var log = new JArray();
                int k = 0;
                foreach (var a in actions.OfType<JObject>())
                {
                    string act = (PS(a, "action") ?? "").ToLowerInvariant();
                    string res = ApplySplineAction(doc, spline, act, a);
                    log.Add(new JObject { ["index"] = k, ["action"] = act, ["result"] = res ?? "OK" });
                    if (res != null && !PB(p, "continue_on_error", false))
                    {
                        CloseSketch(doc, is3D);
                        return WriteOutcome.Fail("SPLINE_EDIT_FAILED", $"actions[{k}] '{act}': {res}");
                    }
                    k++;
                }
                var state = InspectSpline(spline);
                CloseSketch(doc, is3D);
                doc.EditRebuild3();
                return new WriteOutcome
                {
                    RequireNewFeature = false,
                    Feature = skFeat,
                    Extra = new JObject { ["sketch"] = sketchName, ["segment"] = segName, ["actions"] = log, ["spline"] = state }
                };
            });
        }

        private static void CloseSketch(IModelDoc2 doc, bool is3D)
        {
            try
            {
                if (doc.SketchManager.ActiveSketch == null) return;
                if (is3D) doc.SketchManager.Insert3DSketch(true);
                else doc.SketchManager.InsertSketch(true);
            }
            catch { }
        }

        private static ISplineHandle HandleAt(ISketchSpline spline, int pointIndex)
        {
            object[] hs = spline.GetSplineHandles() as object[];
            if (hs == null) return null;
            foreach (var o in hs)
            {
                var h = o as ISplineHandle;
                if (h != null && h.SplinePointNumber == pointIndex) return h;
            }
            return null;
        }

        private static ISketchPoint SplinePointAt(ISketchSpline spline, int index)
        {
            object[] pts = spline.GetPoints2() as object[];
            if (pts == null || index < 0 || index >= pts.Length) return null;
            return pts[index] as ISketchPoint;
        }

        // Returns null on success, else an error string.
        private static string ApplySplineAction(IModelDoc2 doc, ISketchSpline spline, string act, JObject a)
        {
            const double Deg = Math.PI / 180.0;
            switch (act)
            {
                case "inspect":
                    return null;
                case "move_point":
                {
                    var sp = SplinePointAt(spline, PI(a, "index", -1));
                    if (sp == null) return "index out of range (spline points)";
                    return sp.SetCoords(PD(a, "x", sp.X), PD(a, "y", sp.Y), PD(a, "z", sp.Z)) ? null : "SetCoords returned false (point constrained?)";
                }
                case "move_control_point":
                    return spline.ModifyControlPoint(PI(a, "index", -1), PD(a, "x", 0), PD(a, "y", 0), PD(a, "z", 0)) ? null : "ModifyControlPoint returned false";
                case "insert_point":
                    return spline.InsertPoint(PD(a, "x", 0), PD(a, "y", 0), PD(a, "z", 0)) ? null : "InsertPoint returned false (point not on the spline?)";
                case "delete_point":
                {
                    var sp = SplinePointAt(spline, PI(a, "index", -1));
                    if (sp == null) return "index out of range (spline points)";
                    return spline.DeletePoint(sp as SketchPoint) ? null : "DeletePoint returned false (end points cannot be deleted)";
                }
                case "set_tangency":
                {
                    var h = HandleAt(spline, PI(a, "index", -1));
                    if (h == null) return "no spline handle at that point index";
                    h.TangentDriving = true;
                    if (a["radial_deg"] != null) h.TangentRadialDirection = PD(a, "radial_deg", 0) * Deg;
                    if (a["polar_deg"] != null) h.TangentPolarDirection = PD(a, "polar_deg", 0) * Deg;
                    if (a["magnitude"] != null) h.set_TangentMagnitude(PI(a, "side", 0), PD(a, "magnitude", 1));
                    return null;
                }
                case "set_curvature":
                {
                    var h = HandleAt(spline, PI(a, "index", -1));
                    if (h == null) return "no spline handle at that point index";
                    h.CurvatureControlled = true;
                    double rad = PD(a, "radius", 0);
                    if (rad > 0) h.RadiusOfCurvature = rad; else h.Curvature = PD(a, "curvature", 0);
                    return null;
                }
                case "reset_handle":
                {
                    var h = HandleAt(spline, PI(a, "index", -1));
                    if (h == null) return "no spline handle at that point index";
                    h.Reset();
                    return null;
                }
                case "add_tangency_control":
                    return spline.AddTangencyControl(PD(a, "x", 0), PD(a, "y", 0), PD(a, "z", 0)) != null ? null : "AddTangencyControl returned null";
                case "add_curvature_control":
                    return spline.AddCurvatureControl(PD(a, "x", 0), PD(a, "y", 0), PD(a, "z", 0)) != null ? null : "AddCurvatureControl returned null";
                case "relax":
                    spline.RelaxSpline();
                    return null;
                case "simplify":
                    spline.Simplify(PD(a, "tolerance", 0.0001));
                    return null;
                case "proportional":
                    spline.Proportional = PB(a, "value", true);
                    return null;
                case "set_weights":
                {
                    var w = a["weights"] as JArray;
                    if (w == null) return "set_weights requires 'weights' (one per control vertex)";
                    return spline.SetControlVertexWeights(w.Select(t => t.Value<double>()).ToArray()) ? null : "SetControlVertexWeights returned false (count mismatch?)";
                }
                default:
                    return $"unknown action (inspect, move_point, move_control_point, insert_point, delete_point, set_tangency, set_curvature, reset_handle, add_tangency_control, add_curvature_control, relax, simplify, proportional, set_weights)";
            }
        }

        private static JObject InspectSpline(ISketchSpline spline)
        {
            var o = new JObject();
            try
            {
                var pts = new JArray();
                object[] sp = spline.GetPoints2() as object[];
                if (sp != null)
                    foreach (var x in sp)
                    {
                        var q = x as ISketchPoint;
                        if (q != null) pts.Add(new JArray(R9(q.X), R9(q.Y), R9(q.Z)));
                    }
                o["points"] = pts;
            }
            catch { }
            try { o["degree"] = spline.CurveDegree; } catch { }
            try { o["handle_count"] = spline.GetSplineHandleCount(); } catch { }
            try { o["rational"] = spline.IsRationalCurve; } catch { }
            try
            {
                var hs = new JArray();
                object[] h = spline.GetSplineHandles() as object[];
                if (h != null)
                    foreach (var x in h)
                    {
                        var sh = x as ISplineHandle;
                        if (sh == null) continue;
                        hs.Add(new JObject
                        {
                            ["point"] = sh.SplinePointNumber,
                            ["tangent_driving"] = sh.TangentDriving,
                            ["curvature_controlled"] = sh.CurvatureControlled,
                            ["radial_deg"] = Math.Round(sh.TangentRadialDirection * 180.0 / Math.PI, 4),
                            ["polar_deg"] = Math.Round(sh.TangentPolarDirection * 180.0 / Math.PI, 4)
                        });
                    }
                o["handles"] = hs;
            }
            catch { }
            try
            {
                var seg = spline as ISketchSegment;
                if (seg != null) o["length_m"] = R9(seg.GetLength());
            }
            catch { }
            return o;
        }
    }
}
