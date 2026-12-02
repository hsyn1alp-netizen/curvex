// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// Hybrid (solid + surface) modeling for Curvex. Curvex is a SURFACE-modeling MCP, but surface
// work on real products is hybrid: simple shapes are solid features, freeform shapes are surfaces, and
// the result must end as a solid (material, drawings, analysis). These tools give Curvex the solid
// operations that surface work needs, so it does not depend on the original SolidPilot being installed:
//
//   solid_feature     extrude / cut / revolve / revolve_cut / sweep / sweep_cut / loft (incl. up-to-surface)
//   solid_modify      shell / draft / fillet (circular or curvature-continuous G2) / chamfer
//   surface_to_solid  cut_with_surface / knit_solid / thicken_fill / intersect
//   body_ops          hide / show / delete / keep / combine / split / mirror / move_copy
//
// Selection marks follow the official API remarks/examples (each call states its source); every value
// that comes from swconst is resolved at runtime by SwEnum with the verified SW 2026 value as fallback.
// All writes go through RunSurfaceWrite: tree diff + rebuild health + body-count post-conditions +
// automatic rollback of a failed feature.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using CurvexExecution.Models;

namespace CurvexExecution.Services
{
    public partial class SolidWorksService
    {
        private static int EndCond(string ec)
        {
            switch ((ec ?? "blind").ToLowerInvariant())
            {
                case "through_all": return SwEnum.Get("swEndConditions_e", 1, "swEndCondThroughAll");
                case "through_all_both": return SwEnum.Get("swEndConditions_e", 9, "swEndCondThroughAllBoth");
                case "up_to_next": return SwEnum.Get("swEndConditions_e", 11, "swEndCondUpToNext");
                case "up_to_vertex": return SwEnum.Get("swEndConditions_e", 3, "swEndCondUpToVertex");
                case "up_to_surface": return SwEnum.Get("swEndConditions_e", 4, "swEndCondUpToSurface");
                case "offset_from_surface": return SwEnum.Get("swEndConditions_e", 5, "swEndCondOffsetFromSurface");
                case "mid_plane": return SwEnum.Get("swEndConditions_e", 6, "swEndCondMidPlane");
                case "up_to_body": return SwEnum.Get("swEndConditions_e", 7, "swEndCondUpToBody");
                default: return SwEnum.Get("swEndConditions_e", 0, "swEndCondBlind");
            }
        }

        private static bool NeedsDepth(string ec)
        {
            ec = (ec ?? "blind").ToLowerInvariant();
            return ec == "blind" || ec == "mid_plane";
        }

        private static List<IBody2> BodiesFromSpecs(Topo topo, JArray specs, out string err)
        {
            err = null;
            var list = new List<IBody2>();
            if (specs == null) return list;
            foreach (var s in specs.OfType<JObject>())
            {
                int idx = PI(s, "index", -1);
                if (idx < 0 || idx >= topo.Bodies.Count) { err = $"body index {idx} out of range (0..{topo.Bodies.Count - 1}); see analyze_surface(mode='bodies')"; return null; }
                list.Add(topo.Bodies[idx].Body);
            }
            return list;
        }

        private static int SolidCountTopo(Topo topo) { return topo.Bodies.Count(b => b.Kind == "solid"); }

        // =========================================================================================
        // solid_feature
        // =========================================================================================
        public ExecutionResponse SolidFeature(ToolRequest request)
        {
            return RunSurfaceWrite(request, "solid_feature", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var fm = doc.FeatureManager;
                string type = (PS(p, "type") ?? "extrude").ToLowerInvariant();
                bool merge = PB(p, "merge", true);
                int solidsBefore = SolidCountTopo(topo);
                bool isCut = type == "cut" || type == "revolve_cut" || type == "sweep_cut";

                // Optional feature scope: bodies the feature acts on (FeatureExtrusion3 remarks: mark 8).
                var scope = PA(p, "bodies");
                bool useScope = scope != null && scope.Count > 0;

                Func<WriteOutcome> outcomeFor = () =>
                    isCut ? new WriteOutcome { RequireFaceChange = true }
                          : (!merge || solidsBefore == 0) ? new WriteOutcome { MinSolidBodyDelta = 1 }
                                                          : new WriteOutcome { RequireFaceChange = true };

                switch (type)
                {
                    case "extrude":
                    case "cut":
                    {
                        var sk = SketchSpec(p);
                        if (sk == null) return WriteOutcome.Fail("MISSING_PARAMETER", $"{type} requires 'sketch' (a closed profile).");
                        string ec = PS(p, "end_condition") ?? "blind";
                        string ec2 = PS(p, "end_condition2") ?? "";
                        double d1 = PD(p, "depth", 0), d2 = PD(p, "depth2", 0);
                        if (NeedsDepth(ec) && d1 <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", $"end_condition '{ec}' requires depth > 0 (meters).");
                        // FeatureExtrusion3 remarks: profile mark 0, direction 16, START reference 32, END reference 1.
                        if ((err = SelectGroup(doc, topo, sk, 0, ref first, "sketch")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var upTo = PA(p, "up_to");
                        string ecl = ec.ToLowerInvariant();
                        if (ecl == "up_to_surface" || ecl == "offset_from_surface" || ecl == "up_to_body" || ecl == "up_to_vertex")
                        {
                            if (upTo == null) return WriteOutcome.Fail("MISSING_PARAMETER", $"end_condition '{ec}' requires 'up_to' (face / surface body / plane / vertex spec).");
                            if ((err = SelectGroup(doc, topo, upTo, 1, ref first, "up_to")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        }
                        var dir = PA(p, "direction");
                        if (dir != null && (err = SelectGroup(doc, topo, dir, 16, ref first, "direction")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if (useScope && (err = SelectGroup(doc, topo, scope, 8, ref first, "bodies")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);

                        // through_all_both: runtime finding 17.11.2026 — swEndCondThroughAllBoth as T1 cut ONE side
                        // only; two directions with Through All each cut both.
                        if (ecl == "through_all_both") { ec = "through_all"; ec2 = "through_all"; ecl = "through_all"; }
                        int t1 = EndCond(ec);
                        bool twoDir = !string.IsNullOrEmpty(ec2) || d2 > 0;
                        int t2 = twoDir ? EndCond(string.IsNullOrEmpty(ec2) ? "blind" : ec2) : SwEnum.Get("swEndConditions_e", 0, "swEndCondBlind");
                        bool sd = !twoDir && ecl != "mid_plane";
                        if (ecl == "mid_plane") sd = true;
                        double draft = Math.Abs(PD(p, "draft_angle", 0));
                        bool dOut = PB(p, "draft_outward", false);
                        double off = PD(p, "offset", 0);
                        if (ecl == "offset_from_surface") d1 = Math.Abs(off);
                        double startOff = PD(p, "start_offset", 0);
                        int t0 = startOff != 0 ? SwEnum.Get("swStartConditions_e", 3, "swStartOffset") : SwEnum.Get("swStartConditions_e", 0, "swStartSketchPlane");
                        IFeature f;
                        if (type == "extrude")
                            f = fm.FeatureExtrusion3(sd, false, PB(p, "reverse", false), t1, t2, d1, d2,
                                draft > 0, draft > 0 && twoDir, dOut, dOut, draft, draft,
                                PB(p, "offset_reverse", false), false, false, false,
                                merge, true, !useScope, t0, Math.Abs(startOff), startOff < 0);
                        else
                            f = fm.FeatureCut4(sd, PB(p, "flip_side", false), PB(p, "reverse", false), t1, t2, d1, d2,
                                draft > 0, draft > 0 && twoDir, dOut, dOut, draft, draft,
                                PB(p, "offset_reverse", false), false, false, false,
                                PB(p, "normal_cut", false), true, !useScope, false, false, false,
                                t0, Math.Abs(startOff), startOff < 0, false);
                        var o = outcomeFor(); o.Feature = f; return o;
                    }
                    case "revolve":
                    case "revolve_cut":
                    {
                        var sk = SketchSpec(p);
                        if (sk == null) return WriteOutcome.Fail("MISSING_PARAMETER", $"{type} requires 'sketch' (closed profile + a centerline, or pass 'axis').");
                        if ((err = SelectGroup(doc, topo, sk, 0, ref first, "sketch")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        // Same axis mark as the (runtime-verified) revolved surface: 16.
                        var axis = PA(p, "axis");
                        if (axis != null && (err = SelectGroup(doc, topo, axis, PI(p, "axis_mark", 16), ref first, "axis")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if (useScope && (err = SelectGroup(doc, topo, scope, 8, ref first, "bodies")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        double a1 = PD(p, "angle", 2 * Math.PI), a2 = PD(p, "angle2", 0);
                        string rt = (PS(p, "revolve_type") ?? "one_direction").ToLowerInvariant();
                        int blind = SwEnum.Get("swEndConditions_e", 0, "swEndCondBlind");
                        int mid = SwEnum.Get("swEndConditions_e", 6, "swEndCondMidPlane");
                        bool single = rt != "two_direction";
                        var f = fm.FeatureRevolve2(single, true, false, type == "revolve_cut", PB(p, "reverse", false), false,
                            rt == "mid_plane" ? mid : blind, blind, a1, a2, false, false, 0, 0, 0, 0, 0,
                            merge, true, !useScope);
                        var o = outcomeFor(); o.Feature = f; return o;
                    }
                    case "sweep":
                    case "sweep_cut":
                    {
                        // Same marks as sweep_surface (runtime-verified): profile 1, path 4, guides 2.
                        bool circular = PB(p, "circular_profile", false);
                        var prof = SketchSpec(p, "profile");
                        var path = SketchSpec(p, "path");
                        if (path == null) return WriteOutcome.Fail("MISSING_PARAMETER", $"{type} requires 'path'.");
                        if (!circular && prof == null) return WriteOutcome.Fail("MISSING_PARAMETER", $"{type} requires 'profile' (or circular_profile=true + circular_diameter).");
                        if (prof != null && (err = SelectGroup(doc, topo, prof, 1, ref first, "profile")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if ((err = SelectGroup(doc, topo, path, 4, ref first, "path")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if ((err = SelectGroup(doc, topo, PA(p, "guides"), 2, ref first, "guides")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        IFeature f;
                        if (type == "sweep")
                            f = fm.InsertProtrusionSwept4(false, true, PI(p, "twist_control", 0), false, false,
                                PI(p, "start_tangency", 0), PI(p, "end_tangency", 0), false, 0, 0, 0, PI(p, "path_align", 0),
                                merge, true, true, PD(p, "twist_angle", 0), true, circular, PD(p, "circular_diameter", 0), 0);
                        else
                            f = fm.InsertCutSwept4(false, true, (short)PI(p, "twist_control", 0), false, false,
                                (short)PI(p, "start_tangency", 0), (short)PI(p, "end_tangency", 0), false, 0, 0, 0, (short)PI(p, "path_align", 0),
                                true, true, PD(p, "twist_angle", 0), true, false, false, false);
                        var o = outcomeFor(); o.Feature = f; return o;
                    }
                    case "loft":
                    {
                        // Same marks as loft_surface (runtime-verified): profiles 1 in order, guides 2.
                        var profs = PA(p, "profiles");
                        if (profs == null || profs.Count < 2) return WriteOutcome.Fail("MISSING_PARAMETER", "loft requires >= 2 'profiles' (in order).");
                        if ((err = SelectGroup(doc, topo, profs, 1, ref first, "profiles")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if ((err = SelectGroup(doc, topo, PA(p, "guides"), 2, ref first, "guides")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var f = fm.InsertProtrusionBlend2(PB(p, "closed", false), true, false, 1.0,
                            (short)PI(p, "start_tangency", 0), (short)PI(p, "end_tangency", 0), 1, 1, true, true,
                            false, 0, 0, 0, merge, true, true, 0);
                        var o = outcomeFor(); o.Feature = f; return o;
                    }
                    default:
                        return WriteOutcome.Fail("INVALID_PARAMETER", $"solid_feature type '{type}' unknown (extrude, cut, revolve, revolve_cut, sweep, sweep_cut, loft).");
                }
            });
        }

        // =========================================================================================
        // solid_modify
        // =========================================================================================
        public ExecutionResponse SolidModify(ToolRequest request)
        {
            return RunSurfaceWrite(request, "solid_modify", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var fm = doc.FeatureManager;
                string op = (PS(p, "operation") ?? "").ToLowerInvariant();
                switch (op)
                {
                    case "shell":
                    {
                        double t = PD(p, "thickness", 0);
                        if (t <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", "shell requires thickness > 0 (meters).");
                        // Faces to remove (open faces), mark 0. No faces = hollow closed shell (body must be selected).
                        var faces = PA(p, "faces");
                        if (faces != null) { if ((err = SelectGroup(doc, topo, faces, 0, ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err); }
                        else
                        {
                            var b = PA(p, "bodies") ?? new JArray(new JObject { ["type"] = "body", ["index"] = 0 });
                            if ((err = SelectGroup(doc, topo, b, 0, ref first, "bodies")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        }
                        doc.InsertFeatureShell(t, PB(p, "outward", false));
                        return new WriteOutcome { RequireFaceChange = true };
                    }
                    case "draft":
                    {
                        // InsertMultiFaceDraft: neutral plane/face mark 1, faces to draft mark 2.
                        var neutral = PA(p, "neutral");
                        var faces = PA(p, "faces");
                        if (neutral == null || faces == null) return WriteOutcome.Fail("MISSING_PARAMETER", "draft requires 'neutral' (plane/face spec) and 'faces'.");
                        double ang = PD(p, "angle", 0);
                        if (ang <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", "draft requires angle > 0 (RADIANS).");
                        if ((err = SelectGroup(doc, topo, neutral, PI(p, "neutral_mark", 1), ref first, "neutral")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if ((err = SelectGroup(doc, topo, faces, PI(p, "faces_mark", 2), ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        int prop = PB(p, "propagate_tangent", true) ? SwEnum.Get("swDraftFacePropagationType_e", 1, "swFacePropTangent") : 0;
                        var f = fm.InsertMultiFaceDraft(ang, PB(p, "flip", false), false, prop, false, false);
                        return new WriteOutcome { Feature = f, RequireFaceChange = false };
                    }
                    case "fillet":
                    {
                        double r = PD(p, "radius", 0);
                        if (r <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", "fillet requires radius > 0 (meters).");
                        var edges = PA(p, "edges");
                        var faces = PA(p, "faces");
                        if (edges == null && faces == null) return WriteOutcome.Fail("MISSING_PARAMETER", "fillet requires 'edges' (or 'faces' for all edges of those faces).");
                        // Same mark as the runtime-verified fillet_surface edge mode: 1.
                        if ((err = SelectGroup(doc, topo, edges, 1, ref first, "edges")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if ((err = SelectGroup(doc, topo, faces, 1, ref first, "faces")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        string prof = (PS(p, "profile") ?? "circular").ToLowerInvariant();
                        int opts = SwEnum.Get("swFeatureFilletOptions_e", 2, "swFeatureFilletUniformRadius")
                                 | (PB(p, "propagate", true) ? SwEnum.Get("swFeatureFilletOptions_e", 1, "swFeatureFilletPropagate") : 0)
                                 | (prof == "curvature_continuous" ? SwEnum.Get("swFeatureFilletOptions_e", 256, "swFeatureFilletCurvatureContinuous") : 0);
                        var f = fm.FeatureFillet3(opts, r, 0, 0, SwEnum.Get("swFeatureFilletType_e", 0, "swFeatureFilletType_Simple"),
                            0, 0, null, null, null, null, null, null, null) as IFeature;
                        var extra = new JObject();
                        if (f != null && prof == "curvature_continuous")
                        {
                            // Runtime finding 17.11.2026: the CurvatureContinuous OPTION bit (256) is ignored by
                            // FeatureFillet3 (measured G1). Set it on the feature definition instead.
                            try
                            {
                                var fd = f.GetDefinition() as ISimpleFilletFeatureData2;
                                if (fd != null && fd.AccessSelections(doc, null))
                                {
                                    fd.CurvatureContinuous = true;
                                    bool ok = f.ModifyDefinition(fd, doc, null);
                                    extra["curvature_continuous_set"] = ok;
                                }
                            }
                            catch (Exception ex) { extra["curvature_continuous_error"] = ex.Message; }
                        }
                        return new WriteOutcome { Feature = f, RequireFaceChange = true, Extra = extra };
                    }
                    case "chamfer":
                    {
                        var edges = PA(p, "edges");
                        if (edges == null) return WriteOutcome.Fail("MISSING_PARAMETER", "chamfer requires 'edges'.");
                        double d = PD(p, "distance", 0);
                        if (d <= 0) return WriteOutcome.Fail("MISSING_PARAMETER", "chamfer requires distance > 0 (meters).");
                        if ((err = SelectGroup(doc, topo, edges, 0, ref first, "edges")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        double d2 = PD(p, "distance2", 0);
                        int ct = d2 > 0 ? SwEnum.Get("swChamferType_e", 2, "swChamferDistanceDistance") : SwEnum.Get("swChamferType_e", 1, "swChamferAngleDistance");
                        var f = fm.InsertFeatureChamfer(0, ct, d, PD(p, "angle", Math.PI / 4), d2, 0, 0, 0);
                        return new WriteOutcome { Feature = f, RequireFaceChange = true };
                    }
                    default:
                        return WriteOutcome.Fail("INVALID_PARAMETER", $"solid_modify operation '{op}' unknown (shell, draft, fillet, chamfer).");
                }
            });
        }

        // =========================================================================================
        // surface_to_solid — the three documented ways from surfaces to a solid, plus cut with surface
        // =========================================================================================
        public ExecutionResponse SurfaceToSolid(ToolRequest request)
        {
            var p0 = request.Params as JObject ?? new JObject();
            string op = (PS(p0, "operation") ?? "").ToLowerInvariant();
            // Delegate to the existing, runtime-verified tools with the solid options switched on.
            if (op == "knit_solid")
            {
                var p = (JObject)p0.DeepClone();
                p["try_form_solid"] = true; p["require_solid"] = true;
                if (p["solid_fallback"] == null) p["solid_fallback"] = true;
                return KnitSurface(new ToolRequest { OperationId = request.OperationId, Tool = "knit_surface", StateVersion = request.StateVersion, Params = p });
            }
            if (op == "thicken_fill")
            {
                var p = (JObject)p0.DeepClone();
                p["fill_volume"] = true;
                if (p["surface"] == null && p["surfaces"] != null) p["surface"] = p["surfaces"];
                return ThickenSurface(new ToolRequest { OperationId = request.OperationId, Tool = "thicken_surface", StateVersion = request.StateVersion, Params = p });
            }
            if (op == "intersect")
            {
                var p = (JObject)p0.DeepClone();
                p["operation"] = "intersect";
                if (p["bodies"] == null && p["surfaces"] != null) p["bodies"] = p["surfaces"];
                return EditFace(new ToolRequest { OperationId = request.OperationId, Tool = "edit_face", StateVersion = request.StateVersion, Params = p });
            }
            return RunSurfaceWrite(request, "surface_to_solid", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                if (op != "cut_with_surface")
                    return WriteOutcome.Fail("INVALID_PARAMETER", $"surface_to_solid operation '{op}' unknown (cut_with_surface, knit_solid, thicken_fill, intersect).");
                // InsertCutSurface (official example): the cutting surface/plane selected with mark 0.
                var tool = PA(p, "surface") ?? PA(p, "surfaces");
                if (tool == null) return WriteOutcome.Fail("MISSING_PARAMETER", "cut_with_surface requires 'surface' (a face / sheet body / plane spec).");
                // Runtime finding 17.11.2026: a sheet BODY selection works without flip but fails with flip
                // (rebuild error); its FACE works both ways. Body specs are expanded to their faces.
                var expanded = new JArray();
                foreach (var spec in tool.OfType<JObject>())
                {
                    if ((PS(spec, "type") ?? "") == "body")
                    {
                        int bi = PI(spec, "index", -1);
                        if (bi < 0 || bi >= topo.Bodies.Count) return WriteOutcome.Fail("INVALID_PARAMETER", $"surface body index {bi} out of range.");
                        var br = topo.Bodies[bi];
                        for (int fi = br.FaceStart; fi < br.FaceStart + br.FaceCount; fi++) expanded.Add(new JObject { ["type"] = "face", ["index"] = fi });
                    }
                    else expanded.Add(spec);
                }
                tool = expanded;
                if ((err = SelectGroup(doc, topo, tool, 0, ref first, "surface")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                var bodies = BodiesFromSpecs(topo, PA(p, "bodies"), out err);
                if (err != null) return WriteOutcome.Fail("INVALID_PARAMETER", err);
                int cutErr;
                bool scoped = bodies.Count > 0;
                var f = doc.FeatureManager.InsertCutSurface(PB(p, "flip", false), PI(p, "keep_piece_index", 0),
                    scoped, !scoped, scoped ? (object)bodies.Cast<object>().ToArray() : null, out cutErr);
                if (f == null && cutErr != 0)
                    return WriteOutcome.Fail("API_REJECTED", $"InsertCutSurface error {cutErr} (swSurfaceCutFeatureError_e: 1 = bodies not specified, 2 = invalid variant). The surface must fully cross the solid.");
                return new WriteOutcome { Feature = f, RequireFaceChange = true,
                    Extra = new JObject { ["cut_error"] = cutErr, ["hint"] = "compare solid_volume_mm3 before/after: if the wrong side was kept, delete the feature and repeat with flip=true" } };
            });
        }

        // =========================================================================================
        // body_ops — multibody management (master-model technique, Surface Modeling course lesson 8)
        // =========================================================================================
        public ExecutionResponse BodyOps(ToolRequest request)
        {
            return RunSurfaceWrite(request, "body_ops", true, (doc, p, topo) =>
            {
                bool first = true; string err;
                var fm = doc.FeatureManager;
                string op = (PS(p, "operation") ?? "").ToLowerInvariant();
                var bodySpecs = PA(p, "bodies");
                switch (op)
                {
                    case "hide":
                    case "show":
                    {
                        // Display state only: not a feature, no geometry change, nothing in the tree.
                        var bodies = BodiesFromSpecs(topo, bodySpecs, out err);
                        if (err != null) return WriteOutcome.Fail("INVALID_PARAMETER", err);
                        if (bodies.Count == 0) return WriteOutcome.Fail("MISSING_PARAMETER", $"{op} requires 'bodies'.");
                        foreach (var b in bodies) b.HideBody(op == "hide");
                        doc.GraphicsRedraw2();
                        return new WriteOutcome { RequireNewFeature = false, Extra = new JObject { ["bodies"] = bodies.Count, ["visible"] = op == "show" } };
                    }
                    case "delete":
                    case "keep":
                    {
                        if (bodySpecs == null) return WriteOutcome.Fail("MISSING_PARAMETER", $"{op} requires 'bodies'.");
                        if ((err = SelectGroup(doc, topo, bodySpecs, 0, ref first, "bodies")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var f = fm.InsertDeleteBody2(op == "keep");
                        return new WriteOutcome { Feature = f };
                    }
                    case "combine":
                    {
                        var all = BodiesFromSpecs(topo, bodySpecs, out err);
                        if (err != null) return WriteOutcome.Fail("INVALID_PARAMETER", err);
                        if (all.Count < 2) return WriteOutcome.Fail("MISSING_PARAMETER", "combine requires >= 2 'bodies' (the first is the main body for subtract).");
                        string mode = (PS(p, "mode") ?? "add").ToLowerInvariant();
                        int t = mode == "subtract" ? SwEnum.Get("swBodyOperationType_e", 15902, "SWBODYCUT")
                              : mode == "common" ? SwEnum.Get("swBodyOperationType_e", 15901, "SWBODYINTERSECT")
                              : SwEnum.Get("swBodyOperationType_e", 15903, "SWBODYADD");
                        // InsertCombineFeature remarks: for ADD / COMMON the main body is Nothing; the recorded-
                        // macro route selects MainBody with mark 1 (subtract only) and the tool bodies with
                        // mark 2, then passes Nothing + an empty array (runtime finding 17.11.2026: passing the
                        // main body for ADD created nothing).
                        bool sub = mode == "subtract";
                        var specs = bodySpecs.OfType<JObject>().ToList();
                        if (sub && (err = SelectGroup(doc, topo, new JArray(specs[0]), 1, ref first, "main body")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if ((err = SelectGroup(doc, topo, new JArray(specs.Skip(sub ? 1 : 0)), 2, ref first, "tool bodies")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var f = fm.InsertCombineFeature(t, null, new object[0]);
                        return new WriteOutcome { Feature = f, RequireFaceChange = true };
                    }
                    case "split":
                    {
                        // Official example: select the cutting tools, PreSplitBody2 -> resulting bodies,
                        // PostSplitBody2 with every resulting body kept (no save path).
                        var tools = PA(p, "tools");
                        if (tools == null) return WriteOutcome.Fail("MISSING_PARAMETER", "split requires 'tools' (planes / surfaces / sketches that cut the body).");
                        if ((err = SelectGroup(doc, topo, tools, 0, ref first, "tools")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var res = fm.PreSplitBody2() as object[];
                        if (res == null || res.Length < 2) return WriteOutcome.Fail("API_REJECTED", "PreSplitBody2 produced fewer than 2 bodies (the tools do not cut the body).");
                        var marks = res.Select(o => new DispatchWrapper(o)).ToArray();
                        var origins = res.Select(o => new DispatchWrapper(null)).ToArray();
                        var names = res.Select(o => "").ToArray();
                        var f = fm.PostSplitBody2(marks, PB(p, "consume", false), origins, names, "") as IFeature;
                        return new WriteOutcome { Feature = f, MinSolidBodyDelta = topo.Bodies.Any(b => b.Kind == "solid") ? (int?)1 : null };
                    }
                    case "mirror":
                    {
                        // InsertMirrorFeature2 remarks: plane / planar face mark 2, bodies mark 256.
                        var plane = PA(p, "plane");
                        if (plane == null || bodySpecs == null) return WriteOutcome.Fail("MISSING_PARAMETER", "mirror requires 'plane' and 'bodies'.");
                        if ((err = SelectGroup(doc, topo, plane, 2, ref first, "plane")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        if ((err = SelectGroup(doc, topo, bodySpecs, 256, ref first, "bodies")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        bool merge = PB(p, "merge", true);
                        var f = fm.InsertMirrorFeature2(true, false, merge, PB(p, "knit", false), SwEnum.Get("swFeatureScope_e", 0, "swFeatureScope_AllBodies"));
                        return new WriteOutcome { Feature = f, RequireFaceChange = merge, MinSolidBodyDelta = null };
                    }
                    case "move_copy":
                    {
                        if (bodySpecs == null) return WriteOutcome.Fail("MISSING_PARAMETER", "move_copy requires 'bodies'.");
                        if ((err = SelectGroup(doc, topo, bodySpecs, PI(p, "bodies_mark", 1), ref first, "bodies")) != null) return WriteOutcome.Fail("SELECTION_FAILED", err);
                        var v = PA(p, "translate");
                        double tx = v != null && v.Count == 3 ? (double)v[0] : 0, ty = v != null && v.Count == 3 ? (double)v[1] : 0, tz = v != null && v.Count == 3 ? (double)v[2] : 0;
                        bool copy = PB(p, "copy", false);
                        var f = fm.InsertMoveCopyBody2(tx, ty, tz, 0, 0, 0, 0, PD(p, "rotate_x", 0), PD(p, "rotate_y", 0), PD(p, "rotate_z", 0), copy, Math.Max(1, PI(p, "copies", 1)));
                        return new WriteOutcome { Feature = f };
                    }
                    default:
                        return WriteOutcome.Fail("INVALID_PARAMETER", $"body_ops operation '{op}' unknown (hide, show, delete, keep, combine, split, mirror, move_copy).");
                }
            });
        }

        // =========================================================================================
        // reference_image — Sketch Picture for tracing a product photo / drawing (course lesson 7)
        // =========================================================================================
        public ExecutionResponse ReferenceImage(ToolRequest request)
        {
            return RunSurfaceWrite(request, "reference_image", false, (doc, p, topo) =>
            {
                string file = PS(p, "file_path");
                if (string.IsNullOrEmpty(file) || !System.IO.File.Exists(file))
                    return WriteOutcome.Fail("INVALID_PARAMETER", $"reference_image requires an existing image file_path (bmp/jpg/png/tif); got '{file}'.");
                var sm = doc.SketchManager;
                if (doc.SketchManager.ActiveSketch == null)
                    return WriteOutcome.Fail("NO_ACTIVE_SKETCH", "open a 2D sketch first with create_sketch(plane=...); the picture is placed in it.");
                var pic = sm.InsertSketchPicture(file);
                if (pic == null) return WriteOutcome.Fail("API_REJECTED", "InsertSketchPicture returned null (unsupported image format?).");
                double w = PD(p, "width", 0);
                double x = PD(p, "x", 0), y = PD(p, "y", 0);
                try
                {
                    double ow = 0, oh = 0; pic.GetSize(ref ow, ref oh);
                    double sc = w > 0 && ow > 0 ? w / ow : 1.0;
                    pic.SetSize(ow * sc, oh * sc, true);
                    pic.SetOrigin(x, y);
                }
                catch { }
                return new WriteOutcome { RequireNewFeature = false, Extra = new JObject { ["file"] = file } };
            });
        }
    }
}
