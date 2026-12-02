// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// analyze_surface(mode='silhouette'): READ-ONLY. Compares the model's outline in a standard view with a
// reference image so the agent can verify "does it look like what was asked" with a few numbers instead
// of image tokens; the overlay PNG is the escalation path when the numbers are not enough.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Newtonsoft.Json.Linq;
using SolidWorks.Interop.sldworks;

namespace CurvexExecution.Services
{
    public partial class SolidWorksService
    {
        private JObject SilhouetteAnalysis(Topo t, JObject p)
        {
            string view = (PS(p, "view") ?? "right").ToLowerInvariant();
            if (view != "right" && view != "front" && view != "top")
                return ReadError("INVALID_PARAMETER", "silhouette: view must be 'right' (side), 'front' or 'top'.");
            int res = Math.Max(100, Math.Min(1000, PI(p, "resolution", 400)));
            int stations = Math.Max(5, Math.Min(50, PI(p, "stations", 20)));
            double matchIou = PD(p, "match_iou", 0.90);
            double maxDevPct = PD(p, "max_dev_pct", 2.0);
            int bodyIndex = PI(p, "body_index", -1);
            string refPath = PS(p, "reference_image");

            // 1) model silhouette from the face tessellation of the visible bodies
            var tris = new List<float[]>();
            int facesTess = 0, facesNoTess = 0;
            for (int i = 0; i < t.Faces.Count; i++)
            {
                var br = t.Bodies[t.FaceBody[i]];
                if (br.Hidden) continue;
                if (bodyIndex >= 0 && br.Index != bodyIndex) continue;
                float[] tr = null;
                try { tr = t.Faces[i].GetTessTriangles(true) as float[]; } catch { }
                if (tr != null && tr.Length >= 9) { tris.Add(tr); facesTess++; } else facesNoTess++;
            }
            if (tris.Count == 0)
                return ReadError("TESSELLATION_UNAVAILABLE", "silhouette: no face tessellation available (no visible body, or the part is not displayed/rebuilt).");
            var mm = SilhouetteCore.Rasterize(tris, view, res);
            if (mm == null) return ReadError("ANALYSIS_FAILED", "silhouette: the projected model has no extent in this view.");
            int cw, ch, ox, oy;
            var model = SilhouetteCore.CropToBox(mm.Mask, mm.W, mm.H, out cw, out ch, out ox, out oy);
            double mmPerPx = 1000.0 / mm.PxPerM;
            string axis = SilhouetteCore.AxisName(view);
            var result = new JObject
            {
                ["mode"] = "silhouette",
                ["view"] = view,
                ["model_outline_mm"] = new JObject { ["width"] = Math.Round(mm.WidthM * 1000, 2), ["height"] = Math.Round(mm.HeightM * 1000, 2),
                                                     ["horizontal_axis"] = axis },
                ["faces_tessellated"] = facesTess,
                ["method"] = "model: face tessellation projected on the view plane; reference: Otsu threshold, background = border class, " +
                             "largest component; compare: reference scaled to the model length, column-span filled outlines, best of " +
                             "bottom/centre alignment and mirror; deviations in model mm"
            };
            if (facesNoTess > 0) result["faces_without_tessellation"] = facesNoTess;

            string outDir = Path.GetTempPath();
            if (string.IsNullOrEmpty(refPath))
            {
                // No reference: the outline alone (cheap), plus a PNG of it for a visual check if needed.
                string png = Path.Combine(outDir, $"curvex_silhouette_{view}.png");
                try { SaveMaskPng(model, cw, ch, null, png); result["model_png"] = png; } catch (Exception ex) { result["png_error"] = ex.Message; }
                result["note"] = "no reference_image given — outline size only. Pass reference_image='<path to side/top/front view>' to verify the shape.";
                return result;
            }
            if (!File.Exists(refPath)) return ReadError("INVALID_PARAMETER", $"silhouette: reference_image not found: '{refPath}'.");

            // 2) reference segmentation
            SilhouetteCore.RefMask rm;
            try { rm = SegmentImage(refPath); }
            catch (Exception ex) { return ReadError("INVALID_PARAMETER", $"silhouette: cannot read reference_image ({ex.Message}). Use png/jpg/bmp."); }
            if (rm == null) return ReadError("ANALYSIS_FAILED", "silhouette: no object found in the reference image (plain background works best).");

            // 3) compare
            var cmp = SilhouetteCore.Compare(model, cw, ch, mmPerPx, rm.Mask, rm.W, rm.H, mm.HMin * 1000 + ox * mmPerPx, axis, stations, PB(p, "allow_mirror", true));
            if (cmp == null) return ReadError("ANALYSIS_FAILED", "silhouette: comparison failed.");
            foreach (var kv in cmp.Json) result[kv.Key] = kv.Value;

            bool reliable = rm.ForegroundShare > 0.02 && rm.ForegroundShare < 0.95 && rm.ComponentShare > 0.7;
            result["reference"] = new JObject
            {
                ["file"] = refPath, ["image_px"] = $"{rm.ImageW}x{rm.ImageH}", ["object_px"] = $"{rm.W}x{rm.H}",
                ["threshold"] = rm.Threshold, ["foreground_share"] = Math.Round(rm.ForegroundShare, 3),
                ["largest_component_share"] = Math.Round(rm.ComponentShare, 3)
            };
            result["reliable"] = reliable;
            if (!reliable)
                result["reliability_note"] = "the reference segmentation is doubtful (busy background, several objects, or the object fills the frame) — open overlay_png and judge visually.";

            double maxDev = 0;
            foreach (var d in (JArray)cmp.Json["worst_deviations"]) { var v = d["dev_mm"]; if (v != null && v.Type != JTokenType.Null) maxDev = Math.Max(maxDev, Math.Abs(v.Value<double>())); else maxDev = double.PositiveInfinity; }
            double lengthMm = mm.WidthM * 1000;
            double iou = cmp.Json.Value<double>("iou");
            bool match = iou >= matchIou && maxDev <= maxDevPct / 100.0 * lengthMm;
            result["match"] = new JObject
            {
                ["verified"] = match && reliable,
                ["iou_ok"] = iou >= matchIou, ["match_iou"] = matchIou,
                ["max_dev_mm"] = double.IsInfinity(maxDev) ? (JToken)null : Math.Round(maxDev, 2),
                ["max_dev_allowed_mm"] = Math.Round(maxDevPct / 100.0 * lengthMm, 2)
            };

            // 4) overlay for the escalation path
            string overlay = Path.Combine(Path.GetDirectoryName(refPath) ?? outDir, Path.GetFileNameWithoutExtension(refPath) + $"_curvex_overlay_{view}.png");
            try { SaveOverlayPng(cmp, overlay); }
            catch
            {
                overlay = Path.Combine(outDir, Path.GetFileNameWithoutExtension(refPath) + $"_curvex_overlay_{view}.png");
                try { SaveOverlayPng(cmp, overlay); } catch (Exception ex2) { overlay = null; result["overlay_error"] = ex2.Message; }
            }
            if (overlay != null) result["overlay_png"] = overlay + "  (green = both, red = model only, blue = reference only)";
            return result;
        }

        private static SilhouetteCore.RefMask SegmentImage(string path)
        {
            using (var src = new Bitmap(path))
            {
                // Work at <= 800 px on the long side: enough for outline compare, keeps it fast.
                double k = Math.Min(1.0, 800.0 / Math.Max(src.Width, src.Height));
                int w = Math.Max(2, (int)(src.Width * k)), h = Math.Max(2, (int)(src.Height * k));
                using (var bmp = new Bitmap(src, new Size(w, h)))
                {
                    var gray = new byte[w, h];
                    var rect = new Rectangle(0, 0, w, h);
                    var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        var row = new byte[data.Stride];
                        for (int y = 0; y < h; y++)
                        {
                            System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, data.Stride);
                            for (int x = 0; x < w; x++)
                            {
                                byte b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2], a = row[x * 4 + 3];
                                double lum = 0.299 * r + 0.587 * g + 0.114 * b;
                                // transparent pixels count as white background (PNG cut-outs)
                                lum = lum * (a / 255.0) + 255 * (1 - a / 255.0);
                                gray[x, y] = (byte)Math.Max(0, Math.Min(255, Math.Round(lum)));
                            }
                        }
                    }
                    finally { bmp.UnlockBits(data); }
                    return SilhouetteCore.Segment(gray, w, h);
                }
            }
        }

        private static void SaveMaskPng(bool[,] m, int w, int h, bool[,] other, string path)
        {
            using (var bmp = new Bitmap(w, h))
            {
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                        bmp.SetPixel(x, y, m[x, y] ? Color.FromArgb(60, 60, 60) : Color.White);
                bmp.Save(path, ImageFormat.Png);
            }
        }

        private static void SaveOverlayPng(SilhouetteCore.CompareResult c, string path)
        {
            using (var bmp = new Bitmap(c.CanvasW, c.CanvasH))
            {
                for (int x = 0; x < c.CanvasW; x++)
                    for (int y = 0; y < c.CanvasH; y++)
                    {
                        bool a = c.ModelCanvas[x, y], b = c.RefCanvas[x, y];
                        bmp.SetPixel(x, y, a && b ? Color.FromArgb(90, 180, 90) : a ? Color.FromArgb(220, 60, 60) : b ? Color.FromArgb(60, 90, 220) : Color.White);
                    }
                bmp.Save(path, ImageFormat.Png);
            }
        }
    }
}
