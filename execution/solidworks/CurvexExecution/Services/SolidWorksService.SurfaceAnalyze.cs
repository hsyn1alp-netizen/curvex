// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// analyze_surface — read-only surface reader and quality analysis.
//   bodies | faces | edges   enumeration (solid AND sheet bodies, global indices shared by all tools)
//   health                   feature-tree rebuild health (GetErrorCode2 + GetWhatsWrong)
//   validate                 SIX separate properties — feature health, geometric validity (Check3),
//                            boundary state (open edges / loops), closure, watertightness, connectivity —
//                            and a per-body classification: Invalid | Valid open | Valid disconnected |
//                            Valid closed sheet | Watertight solid. "verified" is relative to an optional
//                            expectation (any | open | closed | solid). An open surface is VALID.
//   continuity               G0..G3 across a shared boundary, sampled numerically, gated in order
//   deviation                surface-to-surface distance on a trimmed UV grid (signed, symmetric option)
//   curvature                principal-curvature sampling on one face
// SolidWorks has no numeric API for zebra / curvature / deviation displays, so these are computed here
// from point, normal and closest-point evaluations. Every numeric result states its method and limits.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using CurvexExecution.Models;

namespace CurvexExecution.Services
{
    public partial class SolidWorksService
    {
        private sealed class RefEq : IEqualityComparer<object>
        {
            public new bool Equals(object a, object b) { return ReferenceEquals(a, b); }
            public int GetHashCode(object o) { return RuntimeHelpers.GetHashCode(o); }
        }

        public ExecutionResponse AnalyzeSurface(ToolRequest request)
        {
            return RunSurfaceRead(request, "analyze_surface", (doc, p, topo) =>
            {
                string mode = (PS(p, "mode") ?? "bodies").ToLowerInvariant();
                switch (mode)
                {
                    case "bodies": return AnalyzeBodies(topo, PB(p, "include_check", true));
                    case "faces": return AnalyzeFaces(topo, PI(p, "max_items", 500), PI(p, "body_index", -1));
                    case "edges": return AnalyzeEdges(topo, PI(p, "max_items", 500), PI(p, "body_index", -1), PB(p, "open_only", false));
                    case "health": return AnalyzeHealth(doc);
                    case "validate": return Validate(doc, topo, (PS(p, "expect") ?? "any").ToLowerInvariant(), PB(p, "include_diagnose", true));
                    case "continuity": return Continuity(topo, p);
                    case "deviation": return Deviation(topo, p);
                    case "curvature": return Curvature(topo, p);
                    case "draft": return DraftAnalysis(topo, p);
                    case "edge_curvature": return EdgeCurvature(topo, p);
                    case "silhouette": return SilhouetteAnalysis(topo, p);
                    default:
                        return ReadError("INVALID_PARAMETER", $"analyze_surface mode '{mode}' unknown (bodies, faces, edges, health, validate, continuity, deviation, curvature, draft, edge_curvature).");
                }
            });
        }

        // =========================================================================================
        // vector helpers (meters)
        // =========================================================================================
        private static double[] V(double[] a, int o = 0) { return new[] { a[o], a[o + 1], a[o + 2] }; }
        private static double[] Sub(double[] a, double[] b) { return new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] }; }
        private static double[] Add(double[] a, double[] b, double s) { return new[] { a[0] + s * b[0], a[1] + s * b[1], a[2] + s * b[2] }; }
        private static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
        private static double Len(double[] a) { return Math.Sqrt(Dot(a, a)); }
        private static double[] Cross(double[] a, double[] b) { return new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] }; }
        private static double[] Unit(double[] a) { double l = Len(a); return l < 1e-15 ? new double[] { 0, 0, 0 } : new[] { a[0] / l, a[1] / l, a[2] / l }; }
        private static double[] Scale(double[] a, double s) { return new[] { a[0] * s, a[1] * s, a[2] * s }; }
        private static JArray P3(double[] a) { return new JArray(R9(a[0]), R9(a[1]), R9(a[2])); }

        private static double[] ClosestOnFace(IFace2 f, double[] p)
        {
            var r = f.GetClosestPointOn(p[0], p[1], p[2]) as double[];
            return r != null && r.Length >= 3 ? V(r) : null;
        }

        // Unit surface normal at a point ON the face (EvaluateAtPoint: [normal(3), ...]).
        // Oriented as the FACE normal (flipped when the face runs against its surface sense).
        private static double[] FaceNormalAt(IFace2 f, double[] p)
        {
            var s = f.GetSurface() as ISurface;
            if (s == null) return null;
            var r = s.EvaluateAtPoint(p[0], p[1], p[2]) as double[];
            if (r == null || r.Length < 3) return null;
            var n = Unit(V(r));
            if (Len(n) < 0.5) return null;
            bool sense = true;
            try { sense = f.FaceInSurfaceSense(); } catch { }
            return sense ? n : Scale(n, -1);
        }

        private static string SurfaceKind(IFace2 f)
        {
            try
            {
                var s = f.GetSurface() as ISurface;
                if (s == null) return "unknown";
                if (s.IsPlane()) return "plane";
                if (s.IsCylinder()) return "cylinder";
                if (s.IsCone()) return "cone";
                if (s.IsSphere()) return "sphere";
                if (s.IsTorus()) return "torus";
                if (s.IsOffset()) return "offset";
                if (s.IsSwept()) return "swept";
                if (s.IsRevolved()) return "revolved";
                if (s.IsBlending()) return "blend";
                if (s.IsParametric()) return "bspline";
                if (s.IsForeign()) return "foreign";
                return "other";
            }
            catch { return "unknown"; }
        }

        private static double EdgeLength(IEdge e)
        {
            try
            {
                var cp = e.GetCurveParams3();
                var c = e.GetCurve() as ICurve;
                if (cp == null || c == null) return 0;
                return c.GetLength3(cp.UMinValue, cp.UMaxValue);
            }
            catch { return 0; }
        }

        // n samples along an edge: (point, unit tangent).
        private static List<double[][]> EdgeSamples(IEdge e, int n)
        {
            var list = new List<double[][]>();
            var cp = e.GetCurveParams3();
            if (cp == null) return list;
            double t0 = cp.UMinValue, t1 = cp.UMaxValue;
            for (int i = 0; i < n; i++)
            {
                double t = t0 + (t1 - t0) * (i + 0.5) / n;   // interior samples: avoid vertex singularities
                var r = e.Evaluate2(t, 1) as double[];
                if (r == null || r.Length < 6) continue;
                list.Add(new[] { V(r, 0), Unit(V(r, 3)) });
            }
            return list;
        }

        private static int SampleCount(double lengthM)
        {
            int n = (int)Math.Round(lengthM * 1000.0);   // ~1 sample per mm
            return Math.Max(16, Math.Min(200, n));
        }

        // =========================================================================================
        // bodies / faces / edges
        // =========================================================================================
        private JObject AnalyzeBodies(Topo t, bool includeCheck)
        {
            var arr = new JArray();
            foreach (var b in t.Bodies)
            {
                int open = 0;
                for (int i = b.EdgeStart; i < b.EdgeStart + b.EdgeCount; i++)
                    if (AdjacentFaceCount(t.Edges[i]) == 1) open++;
                var o = new JObject
                {
                    ["index"] = b.Index,
                    ["name"] = b.Name,
                    ["kind"] = b.Kind,
                    ["hidden"] = b.Hidden,
                    ["faces"] = b.FaceCount,
                    ["edges"] = b.EdgeCount,
                    ["face_range"] = new JArray(b.FaceStart, b.FaceStart + b.FaceCount - 1),
                    ["edge_range"] = new JArray(b.EdgeStart, b.EdgeStart + b.EdgeCount - 1),
                    ["open_edges"] = open,
                };
                double area = 0;
                for (int i = b.FaceStart; i < b.FaceStart + b.FaceCount; i++) { try { area += t.Faces[i].GetArea(); } catch { } }
                o["area_mm2"] = Math.Round(area * 1e6, 4);
                try { var box = b.Body.GetBodyBox() as double[]; if (box != null && box.Length >= 6) o["bbox_m"] = new JArray(box.Select(R9)); } catch { }
                if (includeCheck)
                {
                    int faults = CheckFaultCount(b.Body, out _);
                    o["check3_faults"] = faults;
                }
                o["classification"] = Classify(b.Kind, includeCheck ? o.Value<int>("check3_faults") : 0, open, -1, 1);
                arr.Add(o);
            }
            var counts = BodyCounts(t);
            return new JObject { ["mode"] = "bodies", ["summary"] = counts, ["bodies"] = arr, ["index_note"] = "global indices: solid bodies first, then sheet bodies; faces/edges numbered in the same order" };
        }

        private JObject AnalyzeFaces(Topo t, int maxItems, int bodyFilter)
        {
            var arr = new JArray();
            int shown = 0;
            for (int i = 0; i < t.Faces.Count && shown < maxItems; i++)
            {
                if (bodyFilter >= 0 && t.FaceBody[i] != bodyFilter) continue;
                var f = t.Faces[i];
                var o = new JObject { ["index"] = i, ["body"] = t.FaceBody[i], ["body_kind"] = t.Bodies[t.FaceBody[i]].Kind, ["surface"] = SurfaceKind(f) };
                try { o["area_mm2"] = Math.Round(f.GetArea() * 1e6, 4); } catch { }
                try { o["edges"] = f.GetEdgeCount(); } catch { }
                try { o["sense"] = f.FaceInSurfaceSense(); } catch { }
                try { var uv = f.GetUVBounds() as double[]; if (uv != null && uv.Length >= 4) o["uv_bounds"] = new JArray(uv.Take(4).Select(R9)); } catch { }
                try { var box = f.GetBox() as double[]; if (box != null && box.Length >= 6) o["bbox_m"] = new JArray(box.Take(6).Select(R9)); } catch { }
                try
                {
                    object[] es = f.GetEdges() as object[];
                    if (es != null) o["open_edges"] = es.OfType<IEdge>().Count(e => AdjacentFaceCount(e) == 1);
                }
                catch { }
                arr.Add(o);
                shown++;
            }
            return new JObject { ["mode"] = "faces", ["total_faces"] = t.Faces.Count, ["shown"] = shown, ["faces"] = arr };
        }

        private JObject AnalyzeEdges(Topo t, int maxItems, int bodyFilter, bool openOnly)
        {
            var faceIdx = new Dictionary<object, int>(new RefEq());
            for (int i = 0; i < t.Faces.Count; i++) faceIdx[t.Faces[i]] = i;
            var arr = new JArray();
            int shown = 0;
            for (int i = 0; i < t.Edges.Count && shown < maxItems; i++)
            {
                if (bodyFilter >= 0 && t.EdgeBody[i] != bodyFilter) continue;
                var e = t.Edges[i];
                int adjN = AdjacentFaceCount(e);
                if (openOnly && adjN != 1) continue;
                var o = new JObject { ["index"] = i, ["body"] = t.EdgeBody[i], ["open"] = adjN == 1, ["adjacent_faces"] = adjN };
                try
                {
                    var adj = new JArray();
                    object[] fs = e.GetTwoAdjacentFaces2() as object[];
                    if (fs != null)
                        foreach (var f in fs)
                        {
                            if (f == null) continue;
                            int fi;
                            adj.Add(faceIdx.TryGetValue(f, out fi) ? fi : FaceIndexOf(t, f as IFace2));
                        }
                    o["face_indices"] = adj;
                }
                catch { }
                o["length_mm"] = Mm(EdgeLength(e));
                try
                {
                    var c = e.GetCurve() as ICurve;
                    o["curve"] = c == null ? "unknown" : c.IsLine() ? "line" : c.IsCircle() ? "circle" : "other";
                }
                catch { }
                try { double tol = 0; o["tolerant"] = e.IsTolerant(out tol); if (tol > 0) o["tolerance_mm"] = Mm(tol, 6); } catch { }
                try
                {
                    var cp = e.GetCurveParams3();
                    var sp = cp.StartPoint as double[]; var ep = cp.EndPoint as double[];
                    if (sp != null && sp.Length >= 3) o["start_m"] = P3(sp);
                    if (ep != null && ep.Length >= 3) o["end_m"] = P3(ep);
                }
                catch { }
                arr.Add(o);
                shown++;
            }
            return new JObject { ["mode"] = "edges", ["total_edges"] = t.Edges.Count, ["shown"] = shown, ["edges"] = arr };
        }

        // =========================================================================================
        // health
        // =========================================================================================
        private JObject AnalyzeHealth(IModelDoc2 doc)
        {
            var arr = new JArray();
            int errors = 0, warnings = 0, suppressed = 0, total = 0;
            var feat = doc.FirstFeature() as IFeature;
            int guard = 0;
            while (feat != null && guard++ < 5000)
            {
                var h = FeatureHealth(feat);
                total++;
                int code = h.Value<int?>("error_code") ?? 0;
                bool warn = h.Value<bool?>("is_warning") ?? false;
                bool sup = h.Value<bool?>("suppressed") ?? false;
                if (code != 0 && !warn) errors++;
                if (code != 0 && warn) warnings++;
                if (sup) suppressed++;
                if (code != 0 || sup)
                    arr.Add(new JObject { ["name"] = feat.Name, ["type"] = h["type"], ["error_code"] = code, ["is_warning"] = warn, ["suppressed"] = sup });
                feat = feat.GetNextFeature() as IFeature;
            }
            var ww = new JArray();
            try
            {
                object fo = null, co = null, wo = null;
                if (doc.Extension.GetWhatsWrong(out fo, out co, out wo))
                {
                    var fs = fo as object[]; var cs = co as int[]; var ws = wo as bool[];
                    if (fs != null)
                        for (int i = 0; i < fs.Length; i++)
                            ww.Add(new JObject
                            {
                                ["feature"] = (fs[i] as IFeature)?.Name,
                                ["error_code"] = cs != null && i < cs.Length ? cs[i] : 0,
                                ["is_warning"] = ws != null && i < ws.Length && ws[i]
                            });
                }
            }
            catch { }
            return new JObject
            {
                ["mode"] = "health",
                ["features_checked"] = total,
                ["errors"] = errors,
                ["warnings"] = warnings,
                ["suppressed"] = suppressed,
                ["healthy"] = errors == 0,
                ["problem_features"] = arr,
                ["whats_wrong"] = ww
            };
        }

        // =========================================================================================
        // validate — six properties + classification
        // =========================================================================================
        private static int CheckFaultCount(IBody2 body, out JArray faults)
        {
            faults = new JArray();
            try
            {
                var fe = body.Check3;
                if (fe == null) return 0;
                int n = fe.Count;
                for (int i = 0; i < n && i < 50; i++)
                {
                    int code = 0;
                    try { code = fe.ErrorCode[i]; } catch { }
                    faults.Add(new JObject { ["error_code"] = code });
                }
                return n;
            }
            catch { return -1; }   // -1 = Check3 unavailable
        }

        private static string Classify(string kind, int faults, int openEdges, int gaps, int components)
        {
            // Runtime finding (SW 2026, 14.11.2026): IBody2.Diagnose() reports the OPEN BOUNDARY of a valid
            // sheet as a "gap" (open extruded surface -> gaps=1). Gaps therefore only invalidate SOLIDS;
            // a sheet's openness is reported by boundary_state / closure instead.
            if (faults > 0 || (kind == "solid" && gaps > 0)) return "Invalid";
            if (components > 1) return "Valid disconnected";
            if (kind == "solid") return openEdges == 0 ? "Watertight solid" : "Invalid";
            return openEdges == 0 ? "Valid closed sheet" : "Valid open";
        }

        private JObject Validate(IModelDoc2 doc, Topo t, string expect, bool includeDiagnose)
        {
            var health = AnalyzeHealth(doc);
            int featErrors = health.Value<int>("errors");
            var faceIdx = new Dictionary<object, int>(new RefEq());
            for (int i = 0; i < t.Faces.Count; i++) faceIdx[t.Faces[i]] = i;

            var bodies = new JArray();
            bool allValid = true;
            foreach (var b in t.Bodies)
            {
                JArray faults;
                int nFaults = CheckFaultCount(b.Body, out faults);

                // boundary state: open edges and the loops they form (vertex connectivity)
                var openEdges = new List<IEdge>();
                double maxTol = 0; int tolerant = 0;
                for (int i = b.EdgeStart; i < b.EdgeStart + b.EdgeCount; i++)
                {
                    var e = t.Edges[i];
                    if (AdjacentFaceCount(e) == 1) openEdges.Add(e);
                    try { double tol = 0; if (e.IsTolerant(out tol)) { tolerant++; maxTol = Math.Max(maxTol, tol); } } catch { }
                }
                int loops = CountLoops(openEdges);

                // connectivity: face adjacency components inside the body
                int components = FaceComponents(t, b, faceIdx);

                int gaps = -1;
                if (includeDiagnose)
                {
                    try { var dr = b.Body.Diagnose(); gaps = dr != null ? dr.GetGapsCount() : -1; } catch { gaps = -1; }
                }

                string cls = Classify(b.Kind, Math.Max(0, nFaults), openEdges.Count, Math.Max(0, gaps), components);
                if (cls == "Invalid") allValid = false;
                bodies.Add(new JObject
                {
                    ["index"] = b.Index,
                    ["name"] = b.Name,
                    ["kind"] = b.Kind,
                    ["geometric_validity"] = new JObject { ["check3_faults"] = nFaults, ["faults"] = faults, ["valid"] = nFaults == 0, ["note"] = nFaults < 0 ? "Check3 unavailable" : null },
                    ["boundary_state"] = new JObject { ["open_edges"] = openEdges.Count, ["open_loops"] = loops, ["tolerant_edges"] = tolerant, ["max_edge_tolerance_mm"] = Mm(maxTol, 6) },
                    ["closure"] = new JObject { ["closed"] = openEdges.Count == 0 },
                    ["watertightness"] = new JObject
                    {
                        ["watertight"] = b.Kind == "solid" && nFaults == 0 && openEdges.Count == 0 && gaps <= 0,
                        ["diagnose_gaps"] = gaps,
                        ["diagnose_note"] = b.Kind == "sheet" ? "for sheet bodies Diagnose counts open boundaries as gaps; not used for validity" : null,
                        ["note"] = gaps < 0 ? "Diagnose not run/unavailable" : null
                    },
                    ["connectivity"] = new JObject { ["face_components"] = components, ["connected"] = components <= 1 },
                    ["classification"] = cls,
                    ["hidden"] = b.Hidden
                });
            }

            // the expectation
            bool expectationMet;
            string reason;
            // Hidden bodies are construction geometry (hybrid workflow): they must still be VALID, but the
            // open/closed/solid expectation applies to the visible bodies only.
            var classes = bodies.Where(x => !(x.Value<bool?>("hidden") ?? false)).Select(x => x.Value<string>("classification")).ToList();
            switch (expect)
            {
                case "open":
                    expectationMet = classes.Count > 0 && classes.All(c => c == "Valid open");
                    reason = "every body must be a valid open sheet";
                    break;
                case "closed":
                    expectationMet = classes.Count > 0 && classes.All(c => c == "Valid closed sheet" || c == "Watertight solid");
                    reason = "every body must be closed (closed sheet or watertight solid)";
                    break;
                case "solid":
                    expectationMet = classes.Count > 0 && classes.All(c => c == "Watertight solid");
                    reason = "every body must be a watertight solid";
                    break;
                default:
                    expectationMet = true;
                    reason = "no topological expectation (validity only)";
                    break;
            }
            bool verified = featErrors == 0 && allValid && expectationMet;
            return new JObject
            {
                ["mode"] = "validate",
                ["expect"] = expect,
                ["verified"] = verified,
                ["expectation_met"] = expectationMet,
                ["expectation_rule"] = reason,
                ["feature_health"] = new JObject { ["errors"] = featErrors, ["warnings"] = health["warnings"], ["healthy"] = featErrors == 0, ["problem_features"] = health["problem_features"] },
                ["body_count"] = BodyCounts(t),
                ["bodies"] = bodies,
                ["note"] = "An open surface is VALID; 'verified' means valid AND matches 'expect'."
            };
        }

        private static int CountLoops(List<IEdge> edges)
        {
            if (edges.Count == 0) return 0;
            // union-find over edges joined by coincident end points (1 µm)
            int n = edges.Count;
            var parent = Enumerable.Range(0, n).ToArray();
            Func<int, int> find = null;
            find = i => parent[i] == i ? i : (parent[i] = find(parent[i]));
            var ends = new List<double[][]>();
            foreach (var e in edges)
            {
                double[] a = null, b = null;
                try { var cp = e.GetCurveParams3(); a = cp.StartPoint as double[]; b = cp.EndPoint as double[]; } catch { }
                ends.Add(new[] { a, b });
            }
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                {
                    bool join = false;
                    foreach (var pa in ends[i]) foreach (var pb in ends[j])
                            if (pa != null && pb != null && pa.Length >= 3 && pb.Length >= 3 && Len(Sub(V(pa), V(pb))) < 1e-6) join = true;
                    if (join) parent[find(i)] = find(j);
                }
            return Enumerable.Range(0, n).Select(find).Distinct().Count();
        }

        private static int FaceComponents(Topo t, BodyRef b, Dictionary<object, int> faceIdx)
        {
            if (b.FaceCount == 0) return 0;
            var adj = new Dictionary<int, List<int>>();
            for (int i = b.FaceStart; i < b.FaceStart + b.FaceCount; i++) adj[i] = new List<int>();
            for (int i = b.EdgeStart; i < b.EdgeStart + b.EdgeCount; i++)
            {
                object[] fs = null;
                try { fs = t.Edges[i].GetTwoAdjacentFaces2() as object[]; } catch { }
                if (fs == null || fs.Length < 2 || fs[0] == null || fs[1] == null) continue;
                int a, c;
                if (faceIdx.TryGetValue(fs[0], out a) && faceIdx.TryGetValue(fs[1], out c) && adj.ContainsKey(a) && adj.ContainsKey(c))
                { adj[a].Add(c); adj[c].Add(a); }
            }
            var seen = new HashSet<int>();
            int comps = 0;
            foreach (var start in adj.Keys)
            {
                if (seen.Contains(start)) continue;
                comps++;
                var stack = new Stack<int>(); stack.Push(start); seen.Add(start);
                while (stack.Count > 0)
                {
                    int x = stack.Pop();
                    foreach (var y in adj[x]) if (seen.Add(y)) stack.Push(y);
                }
            }
            return comps;
        }

        // =========================================================================================
        // continuity — G0 / G1 / G2 / G3 (estimate) across the boundary of two faces
        // =========================================================================================
        private JObject Continuity(Topo t, JObject p)
        {
            int ia = PI(p, "face_a", -1), ib = PI(p, "face_b", -1);
            if (ia < 0 || ib < 0 || ia >= t.Faces.Count || ib >= t.Faces.Count || ia == ib)
                return ReadError("INVALID_PARAMETER", $"continuity requires two different face indices face_a / face_b in 0..{t.Faces.Count - 1}.");
            var fa = t.Faces[ia]; var fb = t.Faces[ib];
            double g0Tol = PD(p, "g0_tol_mm", 0.01) / 1000.0;
            double g1Tol = PD(p, "g1_tol_deg", 0.1);
            double g2Tol = PD(p, "g2_tol_pct", 5.0);
            double g3Tol = PD(p, "g3_tol_pct", 10.0);
            string upTo = (PS(p, "up_to") ?? "G2").ToUpperInvariant();
            int maxLevel = upTo == "G0" ? 0 : upTo == "G1" ? 1 : upTo == "G3" ? 3 : 2;
            double search = PD(p, "search_radius_mm", 0.5) / 1000.0;

            // 1. boundary edges of face A that lie on face B
            var candidates = new List<IEdge>();
            int edgeIdx = PI(p, "edge", -1);
            if (edgeIdx >= 0)
            {
                if (edgeIdx >= t.Edges.Count) return ReadError("INVALID_PARAMETER", "edge index out of range");
                candidates.Add(t.Edges[edgeIdx]);
            }
            else
            {
                object[] es = fa.GetEdges() as object[];
                if (es != null)
                    foreach (var o in es.OfType<IEdge>())
                    {
                        var probe = EdgeSamples(o, 5);
                        if (probe.Count == 0) continue;
                        double worst = probe.Max(s => { var c = ClosestOnFace(fb, s[0]); return c == null ? double.MaxValue : Len(Sub(c, s[0])); });
                        if (worst <= search) candidates.Add(o);
                    }
            }
            if (candidates.Count == 0)
                return ReadError("NO_SHARED_BOUNDARY", $"no edge of face {ia} lies within {Mm(search)} mm of face {ib}. Pass 'edge' explicitly or raise search_radius_mm.");

            var g0 = new List<double>(); var g1 = new List<double>(); var g2 = new List<double>(); var g3 = new List<double>();
            double worstG2 = -1; JObject worstG2At = null;
            int suspectNormals = 0, samples = 0, g2Flat = 0;
            foreach (var e in candidates)
            {
                double len = EdgeLength(e);
                double h = Math.Max(0.0002, Math.Min(0.002, len * 0.01));   // 0.2..2 mm finite-difference step
                foreach (var s in EdgeSamples(e, SampleCount(len)))
                {
                    var pA = s[0]; var tan = s[1];
                    var qB = ClosestOnFace(fb, pA);
                    var nA = FaceNormalAt(fa, pA);
                    if (qB == null || nA == null) continue;
                    samples++;
                    g0.Add(Len(Sub(qB, pA)));
                    if (Math.Abs(Dot(nA, tan)) > 0.1) suspectNormals++;
                    if (maxLevel < 1) continue;
                    var nB = FaceNormalAt(fb, qB);
                    if (nB == null) continue;
                    if (Dot(nA, nB) < 0) nB = Scale(nB, -1);   // align to A — sheet orientation is arbitrary
                    g1.Add(Math.Acos(Math.Min(1.0, Math.Abs(Dot(nA, nB)))) * 180.0 / Math.PI);
                    if (maxLevel < 2) continue;

                    double kA, kA2, kB, kB2;
                    if (!CrossCurvature(fa, pA, nA, tan, h, out kA, out kA2) || !CrossCurvature(fb, qB, nB, tan, h, out kB, out kB2)) continue;
                    const double kFloor = 0.1;   // 1/m  (radius 10 m): both sides flatter than this → treated as flat
                    // The secant curvature over [0,h] is the curvature at ~h/2, over [0,2h] at ~h. Richardson
                    // extrapolation k(0) = 2 k(h) - k(2h) gives the value AT the boundary; without it a curvature-
                    // continuous fillet (curvature ramping from 0 at the edge) measured ~8 1/m next to a flat face
                    // and was reported as a G2 break (runtime finding 17.11.2026).
                    double kA0 = 2 * kA - kA2, kB0 = 2 * kB - kB2;
                    double kAbsTol = PD(p, "g2_abs_tol_per_m", 1.0);   // |Δk| below this (radius 1 m) is G2 regardless
                    double denom = Math.Max(Math.Max(Math.Abs(kA0), Math.Abs(kB0)), kFloor);
                    double rel = Math.Abs(kA0 - kB0) / denom * 100.0;
                    if (Math.Abs(kA0) < kFloor && Math.Abs(kB0) < kFloor) { rel = 0; g2Flat++; }
                    else if (Math.Abs(kA0 - kB0) < kAbsTol) rel = 0;
                    g2.Add(rel);
                    if (rel > worstG2)
                    {
                        worstG2 = rel;
                        worstG2At = new JObject { ["point_m"] = P3(pA), ["k_a_per_m"] = Math.Round(kA0, 6), ["k_b_per_m"] = Math.Round(kB0, 6), ["k_a_secant_h"] = Math.Round(kA, 6), ["k_b_secant_h"] = Math.Round(kB, 6) };
                    }
                    if (maxLevel < 3) continue;
                    double rA = (kA2 - kA) / h, rB = (kB2 - kB) / h;
                    double rFloor = kFloor / 0.01;
                    double rDen = Math.Max(Math.Max(Math.Abs(rA), Math.Abs(rB)), rFloor);
                    g3.Add(Math.Abs(rA - rB) / rDen * 100.0);
                }
            }
            if (samples == 0) return ReadError("ANALYSIS_FAILED", "no boundary sample could be evaluated (closest-point / normal evaluation failed).");

            var res = new JObject
            {
                ["mode"] = "continuity",
                ["face_a"] = ia,
                ["face_b"] = ib,
                ["boundary_edges"] = candidates.Count,
                ["samples"] = samples
            };
            bool pass0 = g0.Max() <= g0Tol;
            res["G0"] = new JObject { ["max_mm"] = Floor(Mm(g0.Max(), 6)), ["mean_mm"] = Floor(Mm(g0.Average(), 6)), ["tol_mm"] = Mm(g0Tol, 6), ["pass"] = pass0 };
            string achieved = pass0 ? "G0" : "none";
            bool gate = pass0;
            if (maxLevel >= 1)
            {
                if (!gate || g1.Count == 0) res["G1"] = new JObject { ["evaluated"] = false, ["reason"] = gate ? "no normal samples" : "G0 failed" };
                else
                {
                    bool pass1 = g1.Max() <= g1Tol;
                    res["G1"] = new JObject { ["max_deg"] = Math.Round(g1.Max(), 5), ["mean_deg"] = Math.Round(g1.Average(), 5), ["tol_deg"] = g1Tol, ["pass"] = pass1 };
                    gate = pass1; if (pass1) achieved = "G1";
                }
            }
            if (maxLevel >= 2)
            {
                if (!gate || g2.Count == 0) res["G2"] = new JObject { ["evaluated"] = false, ["reason"] = gate ? "curvature estimate failed" : "G1 failed" };
                else
                {
                    bool pass2 = g2.Max() <= g2Tol;
                    res["G2"] = new JObject
                    {
                        ["max_pct"] = Math.Round(g2.Max(), 3), ["mean_pct"] = Math.Round(g2.Average(), 3), ["tol_pct"] = g2Tol, ["pass"] = pass2,
                        ["flat_samples"] = g2Flat, ["worst"] = worstG2At,
                        ["method"] = "normal curvature across the boundary from face-normal finite differences at h and 2h on each side, Richardson-extrapolated to the edge (k0 = 2k(h) - k(2h)); relative difference, flat floor 0.1 1/m, absolute pass |dk| < g2_abs_tol_per_m (default 1 1/m)"
                    };
                    gate = pass2; if (pass2) achieved = "G2";
                }
            }
            if (maxLevel >= 3)
            {
                if (!gate || g3.Count == 0) res["G3"] = new JObject { ["evaluated"] = false, ["reason"] = gate ? "rate estimate failed" : "G2 failed" };
                else
                {
                    bool pass3 = g3.Max() <= g3Tol;
                    res["G3"] = new JObject { ["max_pct"] = Math.Round(g3.Max(), 3), ["tol_pct"] = g3Tol, ["pass"] = pass3, ["estimate"] = true, ["method"] = "curvature rate dk/ds from steps h and 2h — an estimate, not an exact G3 test" };
                    if (pass3) achieved = "G3";
                }
            }
            res["achieved"] = achieved;
            res["reliable"] = suspectNormals <= samples / 10;
            if (suspectNormals > 0) res["normal_sanity_failures"] = suspectNormals;
            return res;
        }

        // Normal curvature of `face` across a boundary at point p (on the face), in the in-surface direction
        // perpendicular to the boundary tangent and pointing INTO the face. Returns k at step h and 2h.
        private static bool CrossCurvature(IFace2 face, double[] p, double[] n0, double[] tangent, double h, out double k1, out double k2)
        {
            k1 = k2 = 0;
            var d = Unit(Cross(n0, tangent));
            if (Len(d) < 0.5) return false;
            // choose the side that lies on the face: stepping off the trimmed face projects back near p
            var qp = ClosestOnFace(face, Add(p, d, h));
            var qm = ClosestOnFace(face, Add(p, d, -h));
            if (qp == null || qm == null) return false;
            if (Len(Sub(qm, p)) > Len(Sub(qp, p))) d = Scale(d, -1);
            double[] kk = new double[2];
            for (int step = 1; step <= 2; step++)
            {
                var q = ClosestOnFace(face, Add(p, d, h * step));
                if (q == null) return false;
                var u = Sub(q, p);
                double s = Len(u);
                if (s < h * step * 0.25) return false;   // could not move into the face
                u = Scale(u, 1.0 / s);
                var n1 = FaceNormalAt(face, q);
                if (n1 == null) return false;
                if (Dot(n1, n0) < 0) n1 = Scale(n1, -1);
                kk[step - 1] = -Dot(Sub(n1, n0), u) / s;
            }
            k1 = kk[0]; k2 = kk[1];
            return true;
        }

        private static double Floor(double mmValue) { return Math.Abs(mmValue) < 0.0001 ? 0.0 : mmValue; }

        // =========================================================================================
        // deviation — surface-to-surface distance
        // =========================================================================================
        private List<int> FaceSet(Topo t, JObject p, string key)
        {
            var list = new List<int>();
            var a = PA(p, key);
            if (a == null) return list;
            foreach (var x in a)
            {
                var o = x as JObject;
                if (o == null) { list.Add(x.Value<int>()); continue; }
                string type = (PS(o, "type") ?? "face").ToLowerInvariant();
                int idx = PI(o, "index", -1);
                if (type == "body" && idx >= 0 && idx < t.Bodies.Count)
                {
                    var b = t.Bodies[idx];
                    for (int i = b.FaceStart; i < b.FaceStart + b.FaceCount; i++) list.Add(i);
                }
                else list.Add(idx);
            }
            return list.Where(i => i >= 0 && i < t.Faces.Count).Distinct().ToList();
        }

        private JObject Deviation(Topo t, JObject p)
        {
            var from = FaceSet(t, p, "from");
            var to = FaceSet(t, p, "to");
            if (from.Count == 0 || to.Count == 0)
                return ReadError("INVALID_PARAMETER", "deviation requires 'from' and 'to' as face indices or {\"type\":\"body\",\"index\":n} specs.");
            double spacing = Math.Max(0.0001, PD(p, "spacing_mm", 1.0) / 1000.0);
            int maxPts = Math.Max(100, Math.Min(10000, PI(p, "max_points", 2000)));
            bool signed = PB(p, "signed", true);
            var ab = DeviationOneWay(t, from, to, spacing, maxPts, signed);
            var res = new JObject { ["mode"] = "deviation", ["from_faces"] = new JArray(from), ["to_faces"] = new JArray(to), ["a_to_b"] = ab };
            if (PB(p, "symmetric", false))
            {
                var ba = DeviationOneWay(t, to, from, spacing, maxPts, signed);
                res["b_to_a"] = ba;
                double m1 = ab.Value<double?>("max_abs_mm") ?? 0, m2 = ba.Value<double?>("max_abs_mm") ?? 0;
                res["hausdorff_mm"] = Math.Max(m1, m2);
            }
            res["method"] = "UV grid on each source face (~spacing, >= 10x10, capped), samples outside the trimmed face discarded, distance = closest point on target faces; " +
                            "samples whose closest point is not along the target normal (overhang past an open edge) are excluded; worst 5 refined on a local sub-grid. Values < 0.0001 mm reported as 0.";
            return res;
        }

        private JObject DeviationOneWay(Topo t, List<int> from, List<int> to, double spacing, int maxPts, bool signed)
        {
            var d = new List<double>();
            var worst = new List<Tuple<double, int, double, double, double, double>>();   // |dist|, face, u, v, du, dv
            int trimmed = 0, overhang = 0, evalFail = 0;
            double totalArea = from.Sum(i => { try { return t.Faces[i].GetArea(); } catch { return 0.0; } });
            foreach (int fi in from)
            {
                var f = t.Faces[fi];
                var s = f.GetSurface() as ISurface;
                var uv = f.GetUVBounds() as double[];
                if (s == null || uv == null || uv.Length < 4) { evalFail++; continue; }
                double area = 0; try { area = f.GetArea(); } catch { }
                int budget = Math.Max(100, (int)(maxPts * (totalArea > 0 ? area / totalArea : 1.0 / from.Count)));
                int n = (int)Math.Ceiling(Math.Sqrt(Math.Max(area, 1e-12)) / spacing);
                n = Math.Max(10, Math.Min(n, (int)Math.Sqrt(budget)));
                double du = (uv[1] - uv[0]) / n, dv = (uv[3] - uv[2]) / n;
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                    {
                        double u = uv[0] + du * (i + 0.5), v = uv[2] + dv * (j + 0.5);
                        double dist; int st = SampleDistance(f, s, u, v, to, t, signed, out dist);
                        if (st == 1) { trimmed++; continue; }
                        if (st == 2) { overhang++; continue; }
                        if (st == 3) { evalFail++; continue; }
                        d.Add(dist);
                        worst.Add(Tuple.Create(Math.Abs(dist), fi, u, v, du, dv));
                    }
            }
            // refine the worst 5 on a local 5x5 sub-grid
            foreach (var w in worst.OrderByDescending(x => x.Item1).Take(5).ToList())
            {
                var f = t.Faces[w.Item2]; var s = f.GetSurface() as ISurface;
                for (int a = -2; a <= 2; a++)
                    for (int b = -2; b <= 2; b++)
                    {
                        if (a == 0 && b == 0) continue;
                        double dist;
                        if (SampleDistance(f, s, w.Item3 + a * w.Item5 / 4, w.Item4 + b * w.Item6 / 4, to, t, signed, out dist) == 0) d.Add(dist);
                    }
            }
            var o = new JObject { ["samples"] = d.Count, ["excluded_outside_trim"] = trimmed, ["excluded_overhang"] = overhang, ["evaluation_failures"] = evalFail };
            if (d.Count == 0) { o["note"] = "no valid samples"; return o; }
            var abs = d.Select(Math.Abs).OrderBy(x => x).ToList();
            o["max_abs_mm"] = Floor(Mm(abs.Last(), 6));
            o["min_abs_mm"] = Floor(Mm(abs.First(), 6));
            o["mean_abs_mm"] = Floor(Mm(abs.Average(), 6));
            o["rms_mm"] = Floor(Mm(Math.Sqrt(abs.Select(x => x * x).Average()), 6));
            o["p95_abs_mm"] = Floor(Mm(abs[(int)Math.Min(abs.Count - 1, Math.Floor(0.95 * (abs.Count - 1)))], 6));
            if (signed) { o["max_signed_mm"] = Floor(Mm(d.Max(), 6)); o["min_signed_mm"] = Floor(Mm(d.Min(), 6)); }
            return o;
        }

        // 0 = ok, 1 = outside trim, 2 = overhang, 3 = evaluation failure
        private static int SampleDistance(IFace2 f, ISurface s, double u, double v, List<int> to, Topo t, bool signed, out double dist)
        {
            dist = 0;
            double[] P;
            try
            {
                var ev = s.Evaluate(u, v, 0, 0) as double[];
                if (ev == null || ev.Length < 3) return 3;
                P = V(ev);
            }
            catch { return 3; }
            var onFace = ClosestOnFace(f, P);
            if (onFace == null) return 3;
            if (Len(Sub(onFace, P)) > 1e-6) return 1;
            double best = double.MaxValue; double[] bestQ = null; IFace2 bestF = null;
            foreach (int ti in to)
            {
                var q = ClosestOnFace(t.Faces[ti], P);
                if (q == null) continue;
                double dd = Len(Sub(q, P));
                if (dd < best) { best = dd; bestQ = q; bestF = t.Faces[ti]; }
            }
            if (bestQ == null) return 3;
            if (best < 1e-10) { dist = 0; return 0; }
            var nT = FaceNormalAt(bestF, bestQ);
            if (nT == null) return 3;
            var dir = Scale(Sub(P, bestQ), 1.0 / best);
            if (Math.Abs(Dot(dir, nT)) < 0.99) return 2;   // closest point is on a boundary, not a foot point
            dist = signed ? best * Math.Sign(Dot(dir, nT)) : best;
            return 0;
        }

        // =========================================================================================
        // curvature — principal curvature sampling on one face
        // =========================================================================================
        private JObject Curvature(Topo t, JObject p)
        {
            int fi = PI(p, "face", -1);
            if (fi < 0 || fi >= t.Faces.Count) return ReadError("INVALID_PARAMETER", $"curvature requires 'face' in 0..{t.Faces.Count - 1}.");
            var f = t.Faces[fi];
            var s = f.GetSurface() as ISurface;
            var uv = f.GetUVBounds() as double[];
            if (s == null || uv == null || uv.Length < 4) return ReadError("ANALYSIS_FAILED", "face has no evaluable surface");
            int n = Math.Max(5, Math.Min(30, PI(p, "grid", 20)));
            var kmax = new List<double>(); var kmin = new List<double>();
            int trimmed = 0, layoutSuspect = 0, gaussNeg = 0, gaussPos = 0;
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    double u = uv[0] + (uv[1] - uv[0]) * (i + 0.5) / n, v = uv[2] + (uv[3] - uv[2]) * (j + 0.5) / n;
                    var ev = s.Evaluate(u, v, 0, 0) as double[];
                    if (ev == null || ev.Length < 3) continue;
                    var P = V(ev);
                    var c = ClosestOnFace(f, P);
                    if (c == null || Len(Sub(c, P)) > 1e-6) { trimmed++; continue; }
                    var r = s.EvaluateAtPoint(P[0], P[1], P[2]) as double[];
                    if (r == null || r.Length < 11) { layoutSuspect++; continue; }
                    // layout assumption: [normal(3), dir_max(3), dir_min(3), k_max, k_min]; sanity: dirs ⟂ normal
                    var nn = V(r, 0); var d1 = V(r, 3);
                    if (Len(d1) > 0.5 && Math.Abs(Dot(Unit(nn), Unit(d1))) > 0.05) layoutSuspect++;
                    double k1 = r[9], k2 = r[10];
                    kmax.Add(Math.Max(k1, k2)); kmin.Add(Math.Min(k1, k2));
                    double g = k1 * k2;
                    if (g < -1e-9) gaussNeg++; else if (g > 1e-9) gaussPos++;
                }
            if (kmax.Count == 0) return ReadError("ANALYSIS_FAILED", "no curvature sample could be evaluated");
            double maxAbs = kmax.Concat(kmin).Max(x => Math.Abs(x));
            return new JObject
            {
                ["mode"] = "curvature",
                ["face"] = fi,
                ["surface"] = SurfaceKind(f),
                ["samples"] = kmax.Count,
                ["excluded_outside_trim"] = trimmed,
                ["k_max_per_m"] = new JArray(Math.Round(kmax.Min(), 6), Math.Round(kmax.Max(), 6)),
                ["k_min_per_m"] = new JArray(Math.Round(kmin.Min(), 6), Math.Round(kmin.Max(), 6)),
                ["min_radius_mm"] = maxAbs > 1e-9 ? Math.Round(1000.0 / maxAbs, 4) : (double?)null,
                ["gaussian_sign"] = new JObject { ["positive"] = gaussPos, ["negative"] = gaussNeg, ["zero"] = kmax.Count - gaussPos - gaussNeg },
                ["reliable"] = layoutSuspect <= kmax.Count / 10,
                ["method"] = "ISurface.EvaluateAtPoint principal curvatures on a trimmed UV grid; reliability flag checks the assumed return layout (principal direction perpendicular to normal)."
            };
        }
    
        // =========================================================================================
        // draft — moldability check: per face, the draft angle of every trimmed UV sample relative to
        // the pull direction (90deg - angle(normal, pull)); classified like SOLIDWORKS Draft Analysis:
        // positive (>= min), negative (<= -min), requires draft (|a| < min), straddle (both signs).
        // =========================================================================================
        private JObject DraftAnalysis(Topo t, JObject p)
        {
            var pullTok = p["pull"] ?? p["vector"];
            double[] pull = { 0, 1, 0 };
            try
            {
                var arr = pullTok is JArray ja ? ja : (pullTok != null ? JArray.Parse(pullTok.ToString()) : null);
                if (arr != null && arr.Count == 3) pull = new[] { (double)arr[0], (double)arr[1], (double)arr[2] };
            }
            catch { return ReadError("INVALID_PARAMETER", "pull must be a JSON vector '[x,y,z]'."); }
            pull = Unit(pull);
            if (Len(pull) < 0.5) return ReadError("INVALID_PARAMETER", "pull vector is zero.");
            double minDeg = PD(p, "min_draft_deg", 1.0);
            int n = Math.Max(5, Math.Min(30, PI(p, "grid", 12)));
            var faceList = new List<int>();
            var ft = p["faces"];
            if (ft != null)
            {
                try { foreach (var x in (ft is JArray a ? a : JArray.Parse(ft.ToString()))) faceList.Add((int)x); }
                catch { return ReadError("INVALID_PARAMETER", "faces must be a JSON list of face indices."); }
            }
            int bi = PI(p, "body_index", -1);
            if (faceList.Count == 0)
                for (int i = 0; i < t.Faces.Count; i++) if (bi < 0 || t.FaceBody[i] == bi) faceList.Add(i);
            var res = new JArray(); int pos = 0, neg = 0, req = 0, strad = 0;
            foreach (int fi in faceList)
            {
                if (fi < 0 || fi >= t.Faces.Count) continue;
                var f = t.Faces[fi]; var s = f.GetSurface() as ISurface; var uv = f.GetUVBounds() as double[];
                if (s == null || uv == null || uv.Length < 4) continue;
                double amin = double.MaxValue, amax = double.MinValue; int cnt = 0;
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                    {
                        double u = uv[0] + (uv[1] - uv[0]) * (i + 0.5) / n, v = uv[2] + (uv[3] - uv[2]) * (j + 0.5) / n;
                        var ev = s.Evaluate(u, v, 0, 0) as double[];
                        if (ev == null || ev.Length < 3) continue;
                        var P = V(ev); var c = ClosestOnFace(f, P);
                        if (c == null || Len(Sub(c, P)) > 1e-6) continue;
                        var nn = FaceNormalAt(f, P); if (nn == null) continue;
                        double a = 90.0 - Math.Acos(Math.Max(-1, Math.Min(1, Dot(nn, pull)))) * 180.0 / Math.PI;
                        amin = Math.Min(amin, a); amax = Math.Max(amax, a); cnt++;
                    }
                if (cnt == 0) continue;
                string cls = amin >= minDeg ? "positive" : amax <= -minDeg ? "negative"
                           : (amax >= minDeg && amin <= -minDeg) ? "straddle" : "requires_draft";
                if (cls == "positive") pos++; else if (cls == "negative") neg++; else if (cls == "straddle") strad++; else req++;
                res.Add(new JObject { ["face"] = fi, ["surface"] = SurfaceKind(f), ["min_deg"] = Math.Round(amin, 3), ["max_deg"] = Math.Round(amax, 3), ["class"] = cls, ["samples"] = cnt });
            }
            return new JObject
            {
                ["mode"] = "draft", ["pull"] = new JArray(pull.Select(x => Math.Round(x, 6))), ["min_draft_deg"] = minDeg,
                ["summary"] = new JObject { ["positive"] = pos, ["negative"] = neg, ["requires_draft"] = req, ["straddle"] = strad },
                ["faces"] = res,
                ["method"] = "trimmed UV grid; draft = 90deg - angle(face normal, pull). Planar faces parallel to the pull report +/-90.",
                ["reliable"] = true
            };
        }

        // =========================================================================================
        // edge_curvature — the numbers behind a curvature comb: curvature / radius along an edge,
        // from the curve's first and second derivatives (k = |r' x r''| / |r'|^3). Inflections and
        // curvature jumps are what a designer looks for in a comb.
        // =========================================================================================
        private JObject EdgeCurvature(Topo t, JObject p)
        {
            int ei = PI(p, "edge", -1);
            if (ei < 0 || ei >= t.Edges.Count) return ReadError("INVALID_PARAMETER", $"edge_curvature requires 'edge' in 0..{t.Edges.Count - 1}.");
            var e = t.Edges[ei];
            var cp = e.GetCurveParams3();
            if (cp == null) return ReadError("ANALYSIS_FAILED", "edge has no curve parameters");
            int n = Math.Max(10, Math.Min(400, PI(p, "samples", 60)));
            var ks = new List<double>(); var samples = new JArray(); int signFlips = 0; double[] prevB = null;
            for (int i = 0; i < n; i++)
            {
                double tt = cp.UMinValue + (cp.UMaxValue - cp.UMinValue) * (i + 0.5) / n;
                var r = e.Evaluate2(tt, 2) as double[];
                if (r == null || r.Length < 9) continue;
                var d1 = V(r, 3); var d2 = V(r, 6);
                var cr = new[] { d1[1] * d2[2] - d1[2] * d2[1], d1[2] * d2[0] - d1[0] * d2[2], d1[0] * d2[1] - d1[1] * d2[0] };
                double l1 = Len(d1); if (l1 < 1e-12) continue;
                double k = Len(cr) / (l1 * l1 * l1);
                ks.Add(k);
                if (prevB != null && Len(cr) > 1e-12 && Dot(prevB, cr) < 0) signFlips++;
                if (Len(cr) > 1e-12) prevB = cr;
                if (i % Math.Max(1, n / 12) == 0) samples.Add(new JObject { ["t"] = Math.Round((double)i / n, 3), ["point_m"] = new JArray(V(r).Select(x => Math.Round(x, 6))), ["k_per_m"] = Math.Round(k, 4), ["radius_mm"] = k > 1e-9 ? Math.Round(1000 / k, 3) : (double?)null });
            }
            if (ks.Count == 0) return ReadError("ANALYSIS_FAILED", "edge could not be evaluated with 2 derivatives");
            double jump = 0; for (int i = 1; i < ks.Count; i++) jump = Math.Max(jump, Math.Abs(ks[i] - ks[i - 1]));
            return new JObject
            {
                ["mode"] = "edge_curvature", ["edge"] = ei, ["samples"] = ks.Count,
                ["k_per_m"] = new JArray(Math.Round(ks.Min(), 4), Math.Round(ks.Max(), 4)),
                ["min_radius_mm"] = ks.Max() > 1e-9 ? Math.Round(1000 / ks.Max(), 3) : (double?)null,
                ["inflections"] = signFlips, ["max_step_k_per_m"] = Math.Round(jump, 4),
                ["comb"] = samples,
                ["method"] = "IEdge.Evaluate2 derivatives; k = |r' x r''| / |r'|^3; inflection = binormal sign flip (planar curves).",
                ["reliable"] = true
            };
        }
}
}
