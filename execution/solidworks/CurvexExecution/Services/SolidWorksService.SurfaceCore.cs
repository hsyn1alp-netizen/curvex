// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// Shared machinery for the Curvex surface layer:
//   * one global topology enumeration (solid bodies first — same order analyze_model uses — then sheet
//     bodies), so face/edge/body indices mean the same thing in every surface tool and in analyze_surface;
//   * a selection-spec resolver (features/sketches/curves by name, faces/edges/bodies by global index,
//     vertices by point, sketch segments by "Name@Sketch") with explicit selection marks;
//   * RunSurfaceWrite: the ONE write pipeline every new surface/curve tool goes through. It never reports
//     success just because an API call returned: success requires (a) a new feature in the tree (tree
//     diff, because several surface APIs return void/bool), (b) that feature's GetErrorCode2 == 0 (or a
//     warning), and (c) the tool's own post-condition (e.g. "a sheet body was added"). Anything else is
//     FAILED with the evidence attached.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using CurvexExecution.Infrastructure;
using CurvexExecution.Models;

namespace CurvexExecution.Services
{
    public partial class SolidWorksService
    {
        // ------------------------------------------------------------------------------------------
        // Topology enumeration
        // ------------------------------------------------------------------------------------------
        internal sealed class BodyRef
        {
            public IBody2 Body;
            public int Index;
            public string Kind;      // "solid" | "sheet"
            public string Name;
            public bool Hidden;
            public int FaceStart, FaceCount, EdgeStart, EdgeCount;
        }

        internal sealed class Topo
        {
            public readonly List<BodyRef> Bodies = new List<BodyRef>();
            public readonly List<IFace2> Faces = new List<IFace2>();
            public readonly List<int> FaceBody = new List<int>();
            public readonly List<IEdge> Edges = new List<IEdge>();
            public readonly List<int> EdgeBody = new List<int>();
        }

        internal Topo EnumerateTopology(IModelDoc2 modelDoc)
        {
            var t = new Topo();
            var part = modelDoc as IPartDoc;
            if (part == null) return t;
            // visibleOnly=false everywhere: hidden construction bodies keep their index (runtime finding
            // 17.11.2026 — hiding a surface renumbered every later body and broke the next selection).
            foreach (int kind in new[] { SwLit.SolidBody, SwLit.SheetBody })
            {
                object[] bodies = null;
                try { bodies = part.GetBodies2(kind, false) as object[]; } catch { }
                if (bodies == null) continue;
                foreach (var o in bodies)
                {
                    var b = o as IBody2;
                    if (b == null) continue;
                    var br = new BodyRef
                    {
                        Body = b,
                        Index = t.Bodies.Count,
                        Kind = kind == SwLit.SolidBody ? "solid" : "sheet",
                        Name = SafeBodyName(b),
                        Hidden = SafeHidden(b),
                        FaceStart = t.Faces.Count,
                        EdgeStart = t.Edges.Count
                    };
                    object[] fs = null;
                    try { fs = b.GetFaces() as object[]; } catch { }
                    if (fs != null)
                        foreach (var f in fs) { var fa = f as IFace2; if (fa != null) { t.Faces.Add(fa); t.FaceBody.Add(br.Index); } }
                    object[] es = null;
                    try { es = b.GetEdges() as object[]; } catch { }
                    if (es != null)
                        foreach (var e in es) { var ed = e as IEdge; if (ed != null) { t.Edges.Add(ed); t.EdgeBody.Add(br.Index); } }
                    br.FaceCount = t.Faces.Count - br.FaceStart;
                    br.EdgeCount = t.Edges.Count - br.EdgeStart;
                    t.Bodies.Add(br);
                }
            }
            return t;
        }

        private static string SafeBodyName(IBody2 b)
        {
            try { return b.Name; } catch { return null; }
        }

        // Number of faces adjacent to an edge (1 = open/boundary edge of a sheet, 2 = interior/manifold).
        internal static int AdjacentFaceCount(IEdge e)
        {
            try
            {
                object[] adj = e.GetTwoAdjacentFaces2() as object[];
                if (adj == null) return 0;
                return adj.Count(a => a != null);
            }
            catch { return 0; }
        }

        internal int FaceIndexOf(Topo t, IFace2 face)
        {
            if (face == null) return -1;
            for (int i = 0; i < t.Faces.Count; i++)
                if (ReferenceEquals(t.Faces[i], face) || ComEquals(t.Faces[i], face)) return i;
            return -1;
        }

        // Two RCWs for the same SolidWorks entity are not always reference-equal; IEntity identity is
        // checked via the modeler's persistent-id-free comparison: same body + same area + same box.
        private static bool ComEquals(IFace2 a, IFace2 b)
        {
            try
            {
                if (Math.Abs(a.GetArea() - b.GetArea()) > 1e-12) return false;
                double[] ba = a.GetBox() as double[], bb = b.GetBox() as double[];
                if (ba == null || bb == null) return false;
                for (int i = 0; i < 6; i++) if (Math.Abs(ba[i] - bb[i]) > 1e-9) return false;
                return true;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------------------------------
        // Small parameter helpers (all lengths METERS, all angles RADIANS at the REST boundary)
        // ------------------------------------------------------------------------------------------
        internal static double PD(JObject p, string key, double def)
        {
            var v = p?[key];
            if (v == null || v.Type == JTokenType.Null) return def;
            try { return v.Value<double>(); } catch { return def; }
        }

        internal static int PI(JObject p, string key, int def)
        {
            var v = p?[key];
            if (v == null || v.Type == JTokenType.Null) return def;
            try { return v.Value<int>(); } catch { return def; }
        }

        internal static bool PB(JObject p, string key, bool def)
        {
            var v = p?[key];
            if (v == null || v.Type == JTokenType.Null) return def;
            try { return v.Value<bool>(); } catch { return def; }
        }

        internal static string PS(JObject p, string key, string def = null)
        {
            var v = p?[key];
            if (v == null || v.Type == JTokenType.Null) return def;
            return v.ToString();
        }

        // A param that may arrive as a JSON array or as a JSON-encoded string (MCP clients send both).
        internal static JArray PA(JObject p, string key)
        {
            var v = p?[key];
            if (v == null || v.Type == JTokenType.Null) return null;
            if (v is JArray a) return a;
            if (v.Type == JTokenType.String)
            {
                string s = v.ToString().Trim();
                if (s.Length == 0) return null;
                try { return JArray.Parse(s); } catch { return null; }
            }
            return new JArray(v);
        }

        internal static double R9(double v) { return Math.Round(v, 9); }
        internal static double Mm(double meters, int digits = 4) { return Math.Round(meters * 1000.0, digits); }

        // ------------------------------------------------------------------------------------------
        // Selection specs
        // ------------------------------------------------------------------------------------------
        // A spec is either a bare string (a feature / sketch / curve / plane name) or an object:
        //   {"type":"feature|sketch|curve|plane|axis|surface", "name":"..."}
        //   {"type":"face|edge|body", "index": n}            (global index from analyze_surface)
        //   {"type":"vertex", "x":..,"y":..,"z":..}
        //   {"type":"sketch_segment|sketch_point", "name":"Spline1@3DSketch1"}
        //   {"type":"by_id", "select_type":"EDGE", "name":"", "x":..,"y":..,"z":..}
        // Optional "mark" overrides the group's default mark.
        // Returns null on success, else an error message.
        internal string SelectSpec(IModelDoc2 doc, Topo topo, JToken spec, bool append, int mark)
        {
            if (spec == null) return "empty selection spec";
            if (spec.Type == JTokenType.String) spec = new JObject { ["type"] = "feature", ["name"] = spec.ToString() };
            var o = spec as JObject;
            if (o == null) return $"selection spec must be a string or object, got {spec.Type}";
            string type = (PS(o, "type") ?? "feature").ToLowerInvariant();
            if (o["mark"] != null) mark = PI(o, "mark", mark);
            string name = PS(o, "name");
            var selMgr = doc.SelectionManager as ISelectionMgr;

            switch (type)
            {
                case "feature":
                case "sketch":
                case "curve":
                case "surface":
                case "plane":
                case "axis":
                {
                    if (string.IsNullOrEmpty(name)) return $"{type} spec requires 'name'";
                    var names = new List<string>();
                    var f = FindFeatureByName(doc, name, names);
                    if (f != null) return f.Select2(append, mark) ? null : $"could not select {type} '{name}'";
                    if (type == "plane" && SelectPlaneFlexible(doc, name, append, mark)) return null;
                    return $"{type} '{name}' not found in the feature tree";
                }
                case "face":
                case "edge":
                case "body":
                {
                    int idx = PI(o, "index", -1);
                    if (type == "face")
                    {
                        if (idx < 0 || idx >= topo.Faces.Count) return $"face index {idx} out of range (0..{topo.Faces.Count - 1}); see analyze_surface(mode='faces')";
                        var sd = selMgr?.CreateSelectData(); if (sd != null) sd.Mark = mark;
                        return ((IEntity)topo.Faces[idx]).Select4(append, sd) ? null : $"could not select face {idx}";
                    }
                    if (type == "edge")
                    {
                        if (idx < 0 || idx >= topo.Edges.Count) return $"edge index {idx} out of range (0..{topo.Edges.Count - 1}); see analyze_surface(mode='edges')";
                        var sd = selMgr?.CreateSelectData(); if (sd != null) sd.Mark = mark;
                        return ((IEntity)topo.Edges[idx]).Select4(append, sd) ? null : $"could not select edge {idx}";
                    }
                    if (idx < 0 || idx >= topo.Bodies.Count) return $"body index {idx} out of range (0..{topo.Bodies.Count - 1}); see analyze_surface(mode='bodies')";
                    var sdb = selMgr?.CreateSelectData(); if (sdb != null) sdb.Mark = mark;
                    return topo.Bodies[idx].Body.Select2(append, sdb) ? null : $"could not select body {idx}";
                }
                case "vertex":
                {
                    double x = PD(o, "x", double.NaN), y = PD(o, "y", double.NaN), z = PD(o, "z", double.NaN);
                    if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(z)) return "vertex spec requires x, y, z (meters)";
                    return doc.Extension.SelectByID2("", "VERTEX", x, y, z, append, mark, null, 0) ? null : $"no vertex at ({x},{y},{z})";
                }
                case "sketch_segment":
                case "sketch_point":
                {
                    if (string.IsNullOrEmpty(name)) return $"{type} spec requires 'name' like 'Spline1@3DSketch1'";
                    string t1 = type == "sketch_segment" ? "SKETCHSEGMENT" : "SKETCHPOINT";
                    if (doc.Extension.SelectByID2(name, t1, 0, 0, 0, append, mark, null, 0)) return null;
                    if (doc.Extension.SelectByID2(name, "EXT" + t1, 0, 0, 0, append, mark, null, 0)) return null;
                    return $"{type} '{name}' not found";
                }
                case "by_id":
                {
                    string st = PS(o, "select_type");
                    if (string.IsNullOrEmpty(st)) return "by_id spec requires select_type (SolidWorks SelectByID2 type string)";
                    return doc.Extension.SelectByID2(name ?? "", st, PD(o, "x", 0), PD(o, "y", 0), PD(o, "z", 0), append, mark, null, 0)
                        ? null : $"SelectByID2('{name}', '{st}') selected nothing";
                }
                default:
                    return $"unknown selection type '{type}' (feature, sketch, curve, surface, plane, axis, face, edge, body, vertex, sketch_segment, sketch_point, by_id)";
            }
        }

        // Select every spec of a group with the group's mark. `append` is false only for the very first
        // selection of the whole operation (it clears the selection). Returns null or an error.
        internal string SelectGroup(IModelDoc2 doc, Topo topo, JArray specs, int mark, ref bool first, string groupName)
        {
            if (specs == null) return null;
            int i = 0;
            foreach (var s in specs)
            {
                string err = SelectSpec(doc, topo, s, !first, mark);
                if (err != null) return $"{groupName}[{i}]: {err}";
                first = false;
                i++;
            }
            return null;
        }

        internal static int SelectedCount(IModelDoc2 doc)
        {
            try { return (doc.SelectionManager as ISelectionMgr)?.GetSelectedObjectCount2(-1) ?? 0; }
            catch { return 0; }
        }

        // The selected objects (any mark), for APIs that take arrays instead of the live selection.
        internal static List<object> SelectedObjects(IModelDoc2 doc, int markFilter)
        {
            var list = new List<object>();
            var sm = doc.SelectionManager as ISelectionMgr;
            if (sm == null) return list;
            int n = sm.GetSelectedObjectCount2(-1);
            for (int i = 1; i <= n; i++)
            {
                if (markFilter >= 0 && sm.GetSelectedObjectMark(i) != markFilter) continue;
                var obj = sm.GetSelectedObject6(i, -1);
                if (obj != null) list.Add(obj);
            }
            return list;
        }

        // ------------------------------------------------------------------------------------------
        // Feature health
        // ------------------------------------------------------------------------------------------
        internal static JObject FeatureHealth(IFeature f)
        {
            var h = new JObject();
            if (f == null) { h["ok"] = false; h["reason"] = "no feature"; return h; }
            try
            {
                bool warn = false;
                int code = f.GetErrorCode2(out warn);
                h["error_code"] = code;
                h["is_warning"] = warn;
                h["ok"] = code == 0 || warn;
            }
            catch (Exception ex) { h["ok"] = false; h["reason"] = "GetErrorCode2 failed: " + ex.Message; }
            try
            {
                var sup = f.IsSuppressed2(SwLitDoc.ThisConfiguration, null) as bool[];
                bool suppressed = sup != null && sup.Length > 0 && sup[0];
                h["suppressed"] = suppressed;
                if (suppressed) h["ok"] = false;
            }
            catch { }
            try { h["type"] = f.GetTypeName2(); } catch { }
            return h;
        }

        internal static List<string> TopLevelFeatureNames(IModelDoc2 doc)
        {
            var names = new List<string>();
            try
            {
                object[] all = doc.FeatureManager.GetFeatures(true) as object[];
                if (all != null)
                    foreach (var o in all) { var f = o as IFeature; if (f != null) names.Add(f.Name); }
            }
            catch { }
            return names;
        }

        private static bool SafeHidden(IBody2 b) { try { return !b.Visible; } catch { return false; } }

        internal static double SolidVolume(Topo t)
        {
            double v = 0;
            foreach (var b in t.Bodies.Where(x => x.Kind == "solid"))
                try { var mp = b.Body.GetMassProperties(1.0) as double[]; if (mp != null && mp.Length > 3) v += mp[3]; } catch { }
            return v;
        }

        internal static double TotalArea(Topo t)
        {
            double a = 0;
            foreach (var f in t.Faces) try { a += f.GetArea(); } catch { }
            return a;
        }

        internal static JObject BodyCounts(Topo t)
        {
            int solid = t.Bodies.Count(b => b.Kind == "solid");
            int sheet = t.Bodies.Count(b => b.Kind == "sheet");
            int open = 0;
            for (int i = 0; i < t.Edges.Count; i++)
                if (t.Bodies[t.EdgeBody[i]].Kind == "sheet" && AdjacentFaceCount(t.Edges[i]) == 1) open++;
            return new JObject
            {
                ["solid_bodies"] = solid,
                ["sheet_bodies"] = sheet,
                ["faces"] = t.Faces.Count,
                ["edges"] = t.Edges.Count,
                ["sheet_open_edges"] = open,
                ["hidden_bodies"] = t.Bodies.Count(b => b.Hidden),
                ["solid_volume_mm3"] = Math.Round(SolidVolume(t) * 1e9, 3),
                ["total_area_mm2"] = Math.Round(TotalArea(t) * 1e6, 3)
            };
        }

        // ------------------------------------------------------------------------------------------
        // The write pipeline
        // ------------------------------------------------------------------------------------------
        internal sealed class WriteOutcome
        {
            public string FailCode;
            public string FailMessage;
            public IFeature Feature;                 // if the API returned one; otherwise the tree diff decides
            public bool RequireNewFeature = true;
            // Post-conditions on body counts (null = not checked). Delta = after - before.
            public int? MinSheetBodyDelta;
            public int? MinSolidBodyDelta;
            public bool RequireFaceChange;
            public JObject Extra;

            public static WriteOutcome Fail(string code, string msg) { return new WriteOutcome { FailCode = code, FailMessage = msg }; }
        }

        internal ExecutionResponse RunSurfaceWrite(ToolRequest request, string tool, bool closeActiveSketch,
            Func<IModelDoc2, JObject, Topo, WriteOutcome> body)
        {
            if (_guard.IsDuplicate(request.OperationId))
                return _guard.GetDuplicate(request.OperationId);
            if (!_guard.IsStateVersionValid(request.StateVersion))
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "INVALID_STATE_VERSION", "Incoming state_version does not match current state.");
            if (!EnsureConnected())
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "COM_ATTACH_FAILED", "SolidWorks process not found or COM not registered.");

            int sv = _guard.GetCurrentStateVersion();
            SwEnum.EnsureLoaded(_solidWorks);
            try
            {
                var p = request.Params as JObject ?? new JObject();
                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, sv, "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");
                if (!(modelDoc is IPartDoc))
                    return BuildFailed(request.OperationId, sv, "NOT_A_PART", $"{tool} works on part documents only.");
                bool keepFailed = PB(p, "keep_failed_feature", false);

                if (closeActiveSketch) ExitActiveSketch(modelDoc);

                var namesBefore = TopLevelFeatureNames(modelDoc);
                var topoBefore = EnumerateTopology(modelDoc);
                var countsBefore = BodyCounts(topoBefore);

                modelDoc.ClearSelection2(true);
                WriteOutcome r = body(modelDoc, p, topoBefore);
                try { modelDoc.ClearSelection2(true); } catch { }

                var namesAfter = TopLevelFeatureNames(modelDoc);
                var before = new HashSet<string>(namesBefore);
                var newFeatures = namesAfter.Where(n => !before.Contains(n)).ToList();

                if (r == null) r = WriteOutcome.Fail("UNEXPECTED_ERROR", "tool body returned no outcome");
                if (r.FailCode != null)
                {
                    string partial = "";
                    if (newFeatures.Count > 0)
                        partial = keepFailed
                            ? $" NOTE: the document DID change — new feature(s) {string.Join(", ", newFeatures)} kept (keep_failed_feature=true)."
                            : " " + RollbackFeatures(modelDoc, newFeatures, null);
                    ExecLog.Write($"{tool} FAILED {r.FailCode}: {r.FailMessage}{partial}");
                    return BuildFailed(request.OperationId, sv, r.FailCode, r.FailMessage + partial);
                }

                IFeature feature = r.Feature;
                if (feature == null && newFeatures.Count > 0)
                    feature = FindFeatureByName(modelDoc, newFeatures[newFeatures.Count - 1], null);

                if (r.RequireNewFeature && (feature == null || newFeatures.Count == 0 && r.Feature == null))
                    return BuildFailed(request.OperationId, sv, "FEATURE_NOT_CREATED",
                        $"{tool}: the SolidWorks call returned without an exception but NO new feature appeared in the tree. " +
                        "Typical causes: wrong/incomplete selection, open profile where a closed one is needed, or geometry the operation cannot build.");

                JObject health = feature != null ? FeatureHealth(feature) : new JObject { ["ok"] = true, ["note"] = "no feature expected" };
                var topoAfter = EnumerateTopology(modelDoc);
                var countsAfter = BodyCounts(topoAfter);

                var problems = new List<string>();
                if (feature != null && !(health.Value<bool?>("ok") ?? false))
                    problems.Add($"feature '{feature.Name}' has rebuild error code {health["error_code"]} (suppressed={health["suppressed"]})");
                int dSheet = countsAfter.Value<int>("sheet_bodies") - countsBefore.Value<int>("sheet_bodies");
                int dSolid = countsAfter.Value<int>("solid_bodies") - countsBefore.Value<int>("solid_bodies");
                if (r.MinSheetBodyDelta != null && dSheet < r.MinSheetBodyDelta.Value)
                    problems.Add($"expected sheet-body delta >= {r.MinSheetBodyDelta}, got {dSheet}");
                if (r.MinSolidBodyDelta != null && dSolid < r.MinSolidBodyDelta.Value)
                    problems.Add($"expected solid-body delta >= {r.MinSolidBodyDelta}, got {dSolid}");
                // Topology OR volume must change (runtime finding 17.11.2026: a correct cut-with-surface kept
                // the face/edge counts — the cut face replaced the old one — and was wrongly rejected).
                double vB = countsBefore.Value<double>("solid_volume_mm3"), vA = countsAfter.Value<double>("solid_volume_mm3");
                double aB = countsBefore.Value<double>("total_area_mm2"), aA = countsAfter.Value<double>("total_area_mm2");
                // Runtime finding 17.11.2026: trimming a sheet in half keeps face/edge counts and has no volume —
                // the surface AREA is what changes.
                bool volChanged = Math.Abs(vA - vB) > Math.Max(1e-3, 1e-7 * Math.Abs(vB))
                               || Math.Abs(aA - aB) > Math.Max(1e-3, 1e-7 * Math.Abs(aB));
                if (r.RequireFaceChange && !volChanged && countsAfter.Value<int>("faces") == countsBefore.Value<int>("faces")
                    && countsAfter.Value<int>("edges") == countsBefore.Value<int>("edges"))
                    problems.Add("expected the topology, solid volume or surface area to change, but all are identical");

                var geo = new JObject
                {
                    ["tool"] = tool,
                    ["feature"] = feature?.Name,
                    ["new_features"] = new JArray(newFeatures),
                    ["health"] = health,
                    ["bodies_before"] = countsBefore,
                    ["bodies_after"] = countsAfter,
                    ["post_conditions"] = problems.Count == 0 ? "PASS" : "FAIL"
                };
                if (r.Extra != null) geo["details"] = r.Extra;

                if (problems.Count > 0)
                {
                    ExecLog.Write($"{tool} post-condition FAIL: {string.Join("; ", problems)}");
                    string fate = keepFailed
                        ? "The feature was KEPT in the tree (keep_failed_feature=true) — inspect with analyze_surface(mode='health')."
                        : RollbackFeatures(modelDoc, newFeatures, feature);
                    return BuildFailed(request.OperationId, sv, "POSTCONDITION_FAILED",
                        $"{tool}: {string.Join("; ", problems)}. {fate} Evidence: {geo.ToString(Newtonsoft.Json.Formatting.None)}");
                }

                var response = new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = sv + 1,
                    CadState = new CadState
                    {
                        StateVersion = sv + 1,
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = "PART",
                        ActiveSketch = null,
                        Features = newFeatures,
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = geo,
                    Error = null
                };
                _guard.RegisterCompleted(request.OperationId, response);
                return response;
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, sv, "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, sv, "UNEXPECTED_ERROR", ex.GetType().Name + ": " + ex.Message);
            }
        }

        // A failed write must not leave a half-built feature behind: it would make the model differ from the
        // state the caller believes in (state_version is NOT bumped on failure) and every later tool would
        // work on a contaminated tree. Deletes the new features newest-first (absorbed sketches survive, as
        // they existed before the call) and rebuilds. Returns a sentence for the error message.
        internal string RollbackFeatures(IModelDoc2 doc, List<string> newFeatures, IFeature apiFeature)
        {
            var names = new List<string>(newFeatures ?? new List<string>());
            try { if (apiFeature != null && !names.Contains(apiFeature.Name)) names.Add(apiFeature.Name); } catch { }
            if (names.Count == 0) return "Nothing was added to the tree.";
            var removed = new List<string>(); var left = new List<string>();
            for (int i = names.Count - 1; i >= 0; i--)
            {
                bool ok = false;
                try
                {
                    var f = FindFeatureByName(doc, names[i], null);
                    if (f == null) { ok = true; }                 // already gone (SolidWorks discarded it)
                    else
                    {
                        doc.ClearSelection2(true);
                        if (f.Select2(false, 0)) ok = doc.Extension.DeleteSelection2(0);
                    }
                }
                catch (Exception ex) { ExecLog.Write($"rollback of '{names[i]}' failed: {ex.Message}"); }
                (ok ? removed : left).Add(names[i]);
            }
            try { doc.ClearSelection2(true); doc.ForceRebuild3(false); } catch { }
            ExecLog.Write($"rollback: removed [{string.Join(", ", removed)}], left [{string.Join(", ", left)}]");
            return left.Count == 0
                ? $"The failed feature(s) {string.Join(", ", removed)} were ROLLED BACK; the model is as before the call."
                : $"Rollback incomplete: could not remove {string.Join(", ", left)} — delete them manually (removed: {string.Join(", ", removed)}).";
        }

        // Read-only pipeline: no state_version bump, no idempotency registration (same contract as
        // verify_state / analyze_model).
        internal ExecutionResponse RunSurfaceRead(ToolRequest request, string tool, Func<IModelDoc2, JObject, Topo, JObject> body)
        {
            if (!EnsureConnected())
                return BuildFailed(request.OperationId, _guard.GetCurrentStateVersion(),
                    "COM_ATTACH_FAILED", "SolidWorks process not found or COM not registered.");
            int sv = _guard.GetCurrentStateVersion();
            try
            {
                var p = request.Params as JObject ?? new JObject();
                var modelDoc = _solidWorks.IActiveDoc2 as IModelDoc2;
                if (modelDoc == null)
                    return BuildFailed(request.OperationId, sv, "NO_ACTIVE_DOCUMENT", "No active document found in SolidWorks.");
                if (!(modelDoc is IPartDoc))
                    return BuildFailed(request.OperationId, sv, "NOT_A_PART", $"{tool} works on part documents only.");
                var topo = EnumerateTopology(modelDoc);
                JObject result = body(modelDoc, p, topo);
                string err = result?.Value<string>("_error");
                if (err != null)
                {
                    string code = result.Value<string>("_code") ?? "ANALYSIS_FAILED";
                    return BuildFailed(request.OperationId, sv, code, err);
                }
                return new ExecutionResponse
                {
                    OperationId = request.OperationId,
                    Status = "COMPLETED",
                    Verified = true,
                    StateVersion = sv,
                    CadState = new CadState
                    {
                        StateVersion = sv,
                        ActiveDocument = modelDoc.GetTitle(),
                        DocumentType = "PART",
                        ActiveSketch = (modelDoc.SketchManager.ActiveSketch as IFeature)?.Name,
                        Features = new List<string>(),
                        Dimensions = new List<string>()
                    },
                    ResultGeometry = result,
                    Error = null
                };
            }
            catch (COMException ex)
            {
                return BuildFailed(request.OperationId, sv, "COM_ERROR", ex.Message);
            }
            catch (Exception ex)
            {
                return BuildFailed(request.OperationId, sv, "UNEXPECTED_ERROR", ex.GetType().Name + ": " + ex.Message);
            }
        }

        // Document fingerprint for the SyncGuard: title/path, top-level feature count, last feature,
        // solid / sheet body counts and face count. Must run on the STA thread.
        public string DocumentFingerprint()
        {
            if (!EnsureConnected()) return "NO_COM";
            var doc = _solidWorks.IActiveDoc2 as IModelDoc2;
            if (doc == null) return "NO_DOC";
            var names = TopLevelFeatureNames(doc);
            int solid = 0, sheet = 0, faces = 0;
            var part = doc as IPartDoc;
            if (part != null)
            {
                foreach (int kind in new[] { SwLit.SolidBody, SwLit.SheetBody })
                {
                    object[] bodies = null;
                    try { bodies = part.GetBodies2(kind, false) as object[]; } catch { }
                    if (bodies == null) continue;
                    foreach (var o in bodies)
                    {
                        var b = o as IBody2; if (b == null) continue;
                        if (kind == SwLit.SolidBody) solid++; else sheet++;
                        try { faces += b.GetFaceCount(); } catch { }
                    }
                }
            }
            string path = null;
            try { path = doc.GetPathName(); } catch { }
            return $"{doc.GetTitle()}|{path}|f{names.Count}|{(names.Count > 0 ? names[names.Count - 1] : "")}|s{solid}|h{sheet}|F{faces}";
        }

        // Close whatever sketch is active: a 3D sketch toggles with Insert3DSketch, a 2D one with InsertSketch.
        internal static void ExitActiveSketch(IModelDoc2 doc)
        {
            try
            {
                var sk = doc.SketchManager.ActiveSketch;
                if (sk == null) return;
                bool is3D = false;
                try { is3D = sk.Is3D(); } catch { }
                if (is3D) doc.SketchManager.Insert3DSketch(true);
                else doc.SketchManager.InsertSketch(true);
            }
            catch { }
        }

        internal static JObject ReadError(string code, string msg) { return new JObject { ["_error"] = msg, ["_code"] = code }; }
    }

    internal static class SwLitDoc
    {
        public const int ThisConfiguration = 1;    // enum=swInConfigurationOpts_e member=swThisConfiguration
    }
}
