// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// Alternative routes (18.11.2026) for the three commands whose native SOLIDWORKS feature calls failed at
// runtime: ruled surface (rebuild error), untrim (no feature), intersection curve (empty sketch). Each
// command first tries its native feature (parametric), and only when that does not produce a healthy,
// measurable result falls back to the SOLIDWORKS geometry kernel (IModeler / IBody2), whose result is
// inserted as a body feature or as 3D-sketch curves. Every result says which route produced it.
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;

namespace CurvexExecution.Services
{
    public partial class SolidWorksService
    {
        // ------------------------------------------------------------------ shared helpers
        private static bool FeatureHealthy(IFeature f)
        {
            if (f == null) return false;
            try { bool w; int e = f.GetErrorCode2(out w); return e == 0; } catch { return true; }
        }

        private static void DeleteFeatureSafe(IModelDoc2 doc, IFeature f)
        {
            if (f == null) return;
            try { doc.ClearSelection2(true); if (f.Select2(false, 0)) doc.Extension.DeleteSelection2(0); doc.ForceRebuild3(false); } catch { }
        }

        private static HashSet<string> FeatureNames(IModelDoc2 doc)
        {
            var h = new HashSet<string>();
            try { for (var tf = doc.FirstFeature() as IFeature; tf != null; tf = tf.GetNextFeature() as IFeature) h.Add(tf.Name); } catch { }
            return h;
        }

        private static IFeature LastNewFeature(IModelDoc2 doc, HashSet<string> before)
        {
            IFeature found = null;
            try { for (var tf = doc.FirstFeature() as IFeature; tf != null; tf = tf.GetNextFeature() as IFeature) if (!before.Contains(tf.Name)) found = tf; } catch { }
            return found;
        }

        // A temporary kernel body becomes a real (non-parametric) body feature in the tree.
        private IFeature InsertBodyFeature(IModelDoc2 doc, object body)
        {
            var part = doc as IPartDoc;
            if (part == null || body == null) return null;
            try { return part.CreateFeatureFromBody3(body, false, 1 /* swCreateFeatureBodyCheck */) as IFeature; }
            catch { try { return part.CreateFeatureFromBody3(body, false, 0) as IFeature; } catch { return null; } }
        }

        private IModeler Modeler() { try { return _solidWorks.GetModeler() as IModeler; } catch { return null; } }

        // ------------------------------------------------------------------ RULED: kernel route
        private IFeature RuledViaModeler(IModelDoc2 doc, List<object> edges, int type, double len, bool flipPull, bool flipDir,
                                        bool trimSew, double angle, bool coord, double x, double y, double z, bool connect, JObject att)
        {
            var mod = Modeler();
            if (mod == null) { att["result"] = "no IModeler"; return null; }
            object bodies = null;
            int status;
            try
            {
                status = mod.CreateRuledSurfaceFromEdge(doc as ModelDoc2, edges.ToArray(), type, len, flipPull, flipDir, trimSew, angle, coord, x, y, z, connect, out bodies);
            }
            catch (Exception ex) { att["result"] = "CreateRuledSurfaceFromEdge threw: " + ex.Message; return null; }
            att["kernel_status"] = status;
            var list = (bodies as object[])?.Where(b => b != null).ToList() ?? (bodies != null ? new List<object> { bodies } : new List<object>());
            if (list.Count == 0) { att["result"] = "kernel returned no body"; return null; }
            IFeature last = null;
            foreach (var b in list) { var f = InsertBodyFeature(doc, b); if (f != null) last = f; }
            att["kernel_bodies"] = list.Count;
            if (last == null) att["result"] = "CreateFeatureFromBody3 returned null";
            return last;
        }

        // ------------------------------------------------------------------ UNTRIM: kernel route
        // The face's own underlying surface over its full UV box = the face with its trims removed.
        // Equivalent to Untrim "all edges" for faces whose natural boundary is the UV box (extrudes, sweeps,
        // lofts, boundaries, fills); internal holes are always removed.
        private IFeature UntrimViaSurface(IModelDoc2 doc, IFace2 face, JObject att)
        {
            var mod = Modeler();
            if (mod == null || face == null) { att["result"] = mod == null ? "no IModeler" : "target is not a face"; return null; }
            try
            {
                var surf = face.GetSurface() as ISurface;
                var uv = face.GetUVBounds() as double[];
                if (surf == null || uv == null || uv.Length < 4) { att["result"] = "no surface / UV bounds"; return null; }
                att["uv_bounds"] = new JArray(uv.Take(4).Select(v => Math.Round(v, 6)));
                if (surf.IsPlane()) { att["result"] = "planar face: the UV box of a plane is not its untrimmed shape — use edit_face delete_patch"; return null; }
                var body = mod.CreateSheetFromSurface(surf, uv);
                if (body == null) { att["result"] = "CreateSheetFromSurface returned null"; return null; }
                var f = InsertBodyFeature(doc, body);
                if (f == null) att["result"] = "CreateFeatureFromBody3 returned null";
                return f;
            }
            catch (Exception ex) { att["result"] = "threw: " + ex.Message; return null; }
        }

        // ------------------------------------------------------------------ INTERSECTION: kernel route
        // Temporary kernel bodies for the entities, IBody2.GetIntersectionEdges2, then every intersection
        // edge drawn as a 3D-sketch spline through sampled points (a line when straight).
        private object TempBodyFor(IModelDoc2 doc, Topo topo, JToken spec, double sizeM, JObject att)
        {
            var js = spec as JObject;
            string type = js?.Value<string>("type") ?? "";
            try
            {
                if (type == "face")
                {
                    int i = js.Value<int>("index");
                    if (i < 0 || i >= topo.Faces.Count) return null;
                    return topo.Faces[i].CreateSheetBody();
                }
                if (type == "body")
                {
                    int i = js.Value<int>("index");
                    if (i < 0 || i >= topo.Bodies.Count) return null;
                    return topo.Bodies[i].Body.Copy();
                }
                if (type == "plane")
                {
                    var feat = FindFeatureByName(doc, js.Value<string>("name"), null);
                    var rp = feat?.GetSpecificFeature2() as IRefPlane;
                    var tr = rp?.Transform;
                    var a = tr?.ArrayData as double[];
                    if (a == null || a.Length < 12) return null;
                    // MathTransform ArrayData: rotation rows (x axis 0..2, y 3..5, z 6..8), translation 9..11.
                    double[] o = { a[9], a[10], a[11] }, n = { a[6], a[7], a[8] }, r = { a[0], a[1], a[2] };
                    var mod = Modeler();
                    var ps = mod?.CreatePlanarSurface2(o, n, r) as ISurface;
                    if (ps == null) return null;
                    // UV of a plane = distances along ref / (n x ref) from the root point
                    return mod.CreateSheetFromSurface(ps, new[] { -sizeM, sizeM, -sizeM, sizeM });
                }
            }
            catch (Exception ex) { att["temp_body_error"] = ex.Message; }
            return null;
        }

        private int IntersectionViaKernel(IModelDoc2 doc, Topo topo, JArray items, JObject att, out string sketchName)
        {
            sketchName = null;
            // model size for planes: 2x the bounding box diagonal of all faces
            double size = 0.5;
            try
            {
                double mx = 0;
                foreach (var f in topo.Faces) { var b = f.GetBox() as double[]; if (b != null) mx = Math.Max(mx, Math.Sqrt(Math.Pow(b[3] - b[0], 2) + Math.Pow(b[4] - b[1], 2) + Math.Pow(b[5] - b[2], 2)) + Math.Abs(b[0]) + Math.Abs(b[1]) + Math.Abs(b[2])); }
                if (mx > 0) size = 2 * mx;
            }
            catch { }
            var bodies = items.Select(s => TempBodyFor(doc, topo, s, size, att) as IBody2).ToList();
            if (bodies.Any(b => b == null)) { att["result"] = "could not build a temporary body for every entity (face / body / plane specs supported)"; return 0; }
            var polylines = new List<List<double[]>>();
            for (int i = 0; i < bodies.Count; i++)
                for (int j = i + 1; j < bodies.Count; j++)
                {
                    object[] es = null;
                    try { es = bodies[i].GetIntersectionEdges2(bodies[j], false) as object[]; } catch (Exception ex) { att["intersect_error"] = ex.Message; }
                    if (es == null || es.Length == 0) { try { es = bodies[i].GetIntersectionEdges(bodies[j]) as object[]; } catch { } }
                    if (es == null) continue;
                    foreach (var e in es.OfType<IEdge>())
                    {
                        var pts = EdgeSamples(e, 40).Select(s => s[0]).ToList();
                        if (pts.Count >= 2) polylines.Add(pts);
                    }
                }
            att["intersection_edges"] = polylines.Count;
            if (polylines.Count == 0) { att["result"] = "the entities do not intersect (kernel found no edge)"; return 0; }
            var sm = doc.SketchManager;
            doc.ClearSelection2(true);
            sm.Insert3DSketch(true);
            var sk = sm.ActiveSketch;
            if (sk == null) { att["result"] = "Insert3DSketch failed"; return 0; }
            bool oldAdd = sm.AddToDB; sm.AddToDB = true;
            int made = 0;
            try
            {
                foreach (var pl in polylines)
                {
                    var a = pl[0]; var b = pl[pl.Count - 1];
                    double chord = Math.Sqrt(Math.Pow(b[0] - a[0], 2) + Math.Pow(b[1] - a[1], 2) + Math.Pow(b[2] - a[2], 2));
                    double dev = 0;
                    foreach (var q in pl)
                    {
                        // distance of q from the chord a-b
                        double[] ab = { b[0] - a[0], b[1] - a[1], b[2] - a[2] }, aq = { q[0] - a[0], q[1] - a[1], q[2] - a[2] };
                        double[] c = { ab[1] * aq[2] - ab[2] * aq[1], ab[2] * aq[0] - ab[0] * aq[2], ab[0] * aq[1] - ab[1] * aq[0] };
                        dev = Math.Max(dev, chord < 1e-12 ? 0 : Math.Sqrt(c[0] * c[0] + c[1] * c[1] + c[2] * c[2]) / chord);
                    }
                    object seg;
                    if (dev < 1e-6 && chord > 1e-9) seg = sm.CreateLine(a[0], a[1], a[2], b[0], b[1], b[2]);
                    else seg = sm.CreateSpline2(pl.SelectMany(q => q).ToArray(), false);
                    if (seg != null) made++;
                }
            }
            finally { sm.AddToDB = oldAdd; }
            sketchName = (sk as IFeature)?.Name;
            sm.Insert3DSketch(true);
            att["segments"] = made;
            return made;
        }

        // ------------------------------------------------------------------ RULED: geometric route
        // A ruled surface is the set of straight segments from the edge to an offset curve. The offset curve
        // is computed point by point (direction from the adjacent face normal / tangent, or the vector, rotated
        // by the taper angle about the edge tangent), drawn as a 3D-sketch spline, and a 2-profile loft
        // (edge -> spline, no end tangency) produces the ruled surface. Parametric to the sketch.
        private IFeature RuledViaLoft(IModelDoc2 doc, List<object> edges, string rt, double len, double angle, bool flipDir, double[] vec, JObject att)
        {
            IFeature last = null; int built = 0;
            foreach (var e in edges.OfType<IEdge>())
            {
                IFace2 face = null;
                try { face = (e.GetTwoAdjacentFaces2() as object[])?.OfType<IFace2>().FirstOrDefault(); } catch { }
                if (face == null && (rt == "normal" || rt == "tangent")) { att["result"] = "edge has no adjacent face for normal/tangent direction"; continue; }
                var smp = EdgeSamples(e, 30);
                if (smp.Count < 2) { att["result"] = "could not sample the edge"; continue; }
                var pts = new List<double>();
                double[] prevN = null;
                foreach (var s in smp)
                {
                    var pt = s[0]; var t = Unit(s[1]);
                    double[] d;
                    double[] n = face != null ? FaceNormalAt(face, ClosestOnFace(face, pt) ?? pt) : null;
                    if (n != null) { if (prevN != null && Dot(n, prevN) < 0) n = Scale(n, -1); prevN = n; }
                    if (rt == "normal") d = n;
                    else if (rt == "tangent")
                    {
                        d = Unit(Cross(n, t));
                        // point AWAY from the face: a step along d must leave the surface
                        var probe = new[] { pt[0] + d[0] * 1e-4, pt[1] + d[1] * 1e-4, pt[2] + d[2] * 1e-4 };
                        var c = ClosestOnFace(face, probe);
                        if (c != null && Len(Sub(c, probe)) < 2e-5) d = Scale(d, -1);
                    }
                    else if (vec != null)
                    {
                        var v = Unit(vec);
                        d = rt == "perpendicular_to_vector" ? Unit(Cross(t, v)) : v;
                    }
                    else { att["result"] = $"ruled type '{rt}' needs 'vector' for the geometric route"; return null; }
                    if (d == null || Len(d) < 0.5) { att["result"] = "no direction at a sample"; return null; }
                    if (Math.Abs(angle) > 1e-9)
                    {   // Rodrigues rotation of d about t by angle
                        double c = Math.Cos(angle), sn = Math.Sin(angle), k = Dot(t, d);
                        var txd = Cross(t, d);
                        d = Unit(new[] { d[0] * c + txd[0] * sn + t[0] * k * (1 - c), d[1] * c + txd[1] * sn + t[1] * k * (1 - c), d[2] * c + txd[2] * sn + t[2] * k * (1 - c) });
                    }
                    if (flipDir) d = Scale(d, -1);
                    pts.Add(pt[0] + d[0] * len); pts.Add(pt[1] + d[1] * len); pts.Add(pt[2] + d[2] * len);
                }
                // Two 3D sketches — the edge itself (line when straight, else a spline through its samples) and
                // the offset curve — then a loft between the two SKETCHES (sketch-to-sketch loft is runtime-
                // verified). Runtime 18.11.2026: loft edge+sketch was rejected, and boundary edge+sketch CRASHED
                // SOLIDWORKS (RPC_E_SERVERFAULT) — never use those combinations.
                var basePts = new List<double>();
                foreach (var s in smp) { basePts.Add(s[0][0]); basePts.Add(s[0][1]); basePts.Add(s[0][2]); }
                var before = FeatureNames(doc);
                string skA = DrawCurve3D(doc, basePts, att, "base");
                string skB = skA == null ? null : DrawCurve3D(doc, pts, att, "offset");
                if (skA == null || skB == null)
                {
                    foreach (var nm in new[] { skA, skB }) if (nm != null) DeleteFeatureSafe(doc, FindFeatureByName(doc, nm, null));
                    att["result"] = "could not draw the base / offset curves"; continue;
                }
                doc.ClearSelection2(true);
                bool s1 = doc.Extension.SelectByID2(skA, "SKETCH", 0, 0, 0, false, 1, null, 0);
                bool s2 = doc.Extension.SelectByID2(skB, "SKETCH", 0, 0, 0, true, 1, null, 0);
                att["profiles_selected"] = s1 && s2;
                try { doc.InsertLoftRefSurface2(false, false, false, 1.0, 0, 0); } catch (Exception lx) { att["loft_error"] = lx.Message; }
                var f = LastNewFeature(doc, before);
                bool ok = f != null && f.GetTypeName2() != "3DProfileFeature" && FeatureHealthy(f);
                att["loft"] = ok;
                if (!ok)
                {
                    if (f != null && f.GetTypeName2() != "3DProfileFeature") DeleteFeatureSafe(doc, f);
                    DeleteFeatureSafe(doc, FindFeatureByName(doc, skB, null)); DeleteFeatureSafe(doc, FindFeatureByName(doc, skA, null));
                    att["result"] = "loft between the base and offset sketches failed"; continue;
                }
                last = f; built++;
            }
            att["lofts"] = built;
            return last;
        }

        // One open 3D sketch with a line (collinear points) or a spline through the points; returns its name.
        private string DrawCurve3D(IModelDoc2 doc, List<double> xyz, JObject att, string label)
        {
            var sm = doc.SketchManager;
            doc.ClearSelection2(true);
            sm.Insert3DSketch(true);
            var sk = sm.ActiveSketch;
            if (sk == null) return null;
            bool oldAdd = sm.AddToDB; sm.AddToDB = true;
            object seg = null;
            try
            {
                int n = xyz.Count / 3;
                double[] a = { xyz[0], xyz[1], xyz[2] }, b = { xyz[3 * n - 3], xyz[3 * n - 2], xyz[3 * n - 1] };
                double chord = Len(Sub(b, a)), dev = 0;
                for (int i = 0; i < n; i++)
                {
                    double[] q = { xyz[3 * i], xyz[3 * i + 1], xyz[3 * i + 2] };
                    if (chord > 1e-12) dev = Math.Max(dev, Len(Cross(Sub(b, a), Sub(q, a))) / chord);
                }
                seg = dev < 1e-6 && chord > 1e-9 ? sm.CreateLine(a[0], a[1], a[2], b[0], b[1], b[2]) : sm.CreateSpline2(xyz.ToArray(), false);
                att[label + "_curve"] = dev < 1e-6 ? "line" : "spline";
            }
            catch (Exception ex) { att[label + "_error"] = ex.Message; }
            finally { sm.AddToDB = oldAdd; }
            string name = (sk as IFeature)?.Name;
            sm.Insert3DSketch(true);
            if (seg == null) { if (name != null) DeleteFeatureSafe(doc, FindFeatureByName(doc, name, null)); return null; }
            return name;
        }
    }
}
