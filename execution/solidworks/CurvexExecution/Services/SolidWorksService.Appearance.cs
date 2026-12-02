using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;
using CurvexExecution.Models;

namespace CurvexExecution.Services
{
    // =========================================================================================
    // set_appearance — colour + finish on bodies / faces / features / the whole part.
    // Uses the documented MaterialPropertyValues arrays (9 doubles: R, G, B [0..1], Ambient,
    // Diffuse, Specular, Shininess, Transparency, Emission). Display only: no feature, no
    // geometry change. Face colour overrides body colour, body overrides feature / part.
    // =========================================================================================
    public partial class SolidWorksService
    {
        // name -> R, G, B, ambient, diffuse, specular, shininess, transparency, emission
        private static readonly Dictionary<string, double[]> _finishes = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["cast_aluminum"]   = new[] { 0.70, 0.71, 0.72, 0.55, 0.75, 0.45, 0.30, 0.0, 0.0 },
            ["machined_aluminum"] = new[] { 0.80, 0.81, 0.83, 0.50, 0.80, 0.85, 0.70, 0.0, 0.0 },
            ["titanium"]        = new[] { 0.56, 0.57, 0.60, 0.45, 0.70, 0.95, 0.85, 0.0, 0.0 },
            ["satin_steel"]     = new[] { 0.62, 0.63, 0.65, 0.45, 0.70, 0.60, 0.45, 0.0, 0.0 },
            ["chrome"]          = new[] { 0.86, 0.87, 0.90, 0.40, 0.60, 1.00, 1.00, 0.0, 0.0 },
            ["polished_gold"]   = new[] { 0.85, 0.65, 0.20, 0.45, 0.75, 1.00, 0.90, 0.0, 0.0 },
            ["copper"]          = new[] { 0.78, 0.45, 0.28, 0.45, 0.75, 0.90, 0.80, 0.0, 0.0 },
            ["brass"]           = new[] { 0.80, 0.68, 0.35, 0.45, 0.75, 0.90, 0.80, 0.0, 0.0 },
            ["heat_blued_steel"] = new[] { 0.25, 0.27, 0.45, 0.45, 0.70, 0.85, 0.75, 0.0, 0.0 },
            ["matte_black"]     = new[] { 0.08, 0.08, 0.09, 0.50, 0.70, 0.10, 0.10, 0.0, 0.0 },
            ["gloss_black"]     = new[] { 0.05, 0.05, 0.06, 0.50, 0.70, 0.90, 0.90, 0.0, 0.0 },
            ["carbon"]          = new[] { 0.12, 0.12, 0.13, 0.50, 0.70, 0.70, 0.60, 0.0, 0.0 },
            ["red_anodized"]    = new[] { 0.70, 0.08, 0.10, 0.45, 0.75, 0.70, 0.60, 0.0, 0.0 },
            ["blue_anodized"]   = new[] { 0.10, 0.25, 0.70, 0.45, 0.75, 0.70, 0.60, 0.0, 0.0 },
            ["ceramic_white"]   = new[] { 0.95, 0.95, 0.93, 0.55, 0.80, 0.80, 0.70, 0.0, 0.0 },
            ["cobalt_glaze"]    = new[] { 0.11, 0.18, 0.48, 0.50, 0.80, 0.90, 0.85, 0.0, 0.0 },
            ["rubber"]          = new[] { 0.15, 0.15, 0.15, 0.50, 0.70, 0.05, 0.05, 0.0, 0.0 },
            ["glass"]           = new[] { 0.80, 0.88, 0.92, 0.40, 0.50, 1.00, 1.00, 0.7, 0.0 },
        };

        private static bool TryHex(string hex, out double r, out double g, out double b)
        {
            r = g = b = 0;
            if (string.IsNullOrEmpty(hex)) return false;
            hex = hex.Trim().TrimStart('#');
            if (hex.Length != 6) return false;
            if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v)) return false;
            r = ((v >> 16) & 0xFF) / 255.0; g = ((v >> 8) & 0xFF) / 255.0; b = (v & 0xFF) / 255.0;
            return true;
        }

        public ExecutionResponse SetAppearance(ToolRequest request)
        {
            return RunSurfaceWrite(request, "set_appearance", false, (doc, p, topo) =>
            {
                string finish = PS(p, "finish") ?? "";
                double[] vals;
                if (!string.IsNullOrEmpty(finish))
                {
                    if (!_finishes.TryGetValue(finish, out var preset))
                        return WriteOutcome.Fail("INVALID_PARAMETER", $"finish '{finish}' unknown ({string.Join(", ", _finishes.Keys)}).");
                    vals = (double[])preset.Clone();
                }
                else vals = new[] { 0.7, 0.7, 0.7, 0.5, 0.75, 0.5, 0.4, 0.0, 0.0 };
                string hex = PS(p, "color");
                if (!string.IsNullOrEmpty(hex))
                {
                    if (!TryHex(hex, out double r, out double g, out double b))
                        return WriteOutcome.Fail("INVALID_PARAMETER", $"color must be '#RRGGBB'; got '{hex}'.");
                    vals[0] = r; vals[1] = g; vals[2] = b;
                }
                if (p["shininess"] != null) vals[6] = Math.Max(0, Math.Min(1, PD(p, "shininess", vals[6])));
                if (p["specular"] != null) vals[5] = Math.Max(0, Math.Min(1, PD(p, "specular", vals[5])));
                if (p["transparency"] != null) vals[7] = Math.Max(0, Math.Min(1, PD(p, "transparency", vals[7])));

                const int allConfigs = 2; // swInConfigurationOpts_e.swAllConfiguration
                var targets = PA(p, "targets");
                if (targets == null || targets.Count == 0)
                    return WriteOutcome.Fail("MISSING_PARAMETER", "set_appearance requires 'targets' (body / face / feature specs, or [{\"type\":\"part\"}]).");
                int nBody = 0, nFace = 0, nFeat = 0, nPart = 0;
                var errors = new List<string>();
                foreach (var t in targets.OfType<JObject>())
                {
                    string type = (PS(t, "type") ?? "").ToLowerInvariant();
                    try
                    {
                        switch (type)
                        {
                            case "part":
                            {
                                var part = doc as IPartDoc;
                                if (part == null) { errors.Add("active document is not a part"); break; }
                                part.MaterialPropertyValues = vals;
                                nPart++;
                                break;
                            }
                            case "body":
                            {
                                int i = PI(t, "index", -1);
                                if (i < 0 || i >= topo.Bodies.Count) { errors.Add($"body index {i} out of range (0..{topo.Bodies.Count - 1})"); break; }
                                topo.Bodies[i].Body.MaterialPropertyValues2 = vals;
                                nBody++;
                                break;
                            }
                            case "face":
                            {
                                int i = PI(t, "index", -1);
                                if (i < 0 || i >= topo.Faces.Count) { errors.Add($"face index {i} out of range (0..{topo.Faces.Count - 1})"); break; }
                                topo.Faces[i].MaterialPropertyValues = vals;
                                nFace++;
                                break;
                            }
                            case "feature":
                            {
                                string name = PS(t, "name");
                                var f = string.IsNullOrEmpty(name) ? null : FindFeatureByName(doc, name, null);
                                if (f == null) { errors.Add($"feature '{name}' not found"); break; }
                                f.SetMaterialPropertyValues2(vals, allConfigs, null);
                                nFeat++;
                                break;
                            }
                            default:
                                errors.Add($"target type '{type}' unknown (part, body, face, feature)");
                                break;
                        }
                    }
                    catch (Exception ex) { errors.Add($"{type}: {ex.Message}"); }
                }
                int applied = nBody + nFace + nFeat + nPart;
                if (applied == 0)
                    return WriteOutcome.Fail("API_REJECTED", "no appearance applied: " + string.Join("; ", errors));
                doc.GraphicsRedraw2();
                var extra = new JObject
                {
                    ["applied"] = new JObject { ["bodies"] = nBody, ["faces"] = nFace, ["features"] = nFeat, ["part"] = nPart },
                    ["rgb"] = new JArray(Math.Round(vals[0], 3), Math.Round(vals[1], 3), Math.Round(vals[2], 3)),
                };
                if (!string.IsNullOrEmpty(finish)) extra["finish"] = finish;
                if (errors.Count > 0) extra["skipped"] = new JArray(errors);
                return new WriteOutcome { RequireNewFeature = false, Extra = extra };
            });
        }
    }
}
