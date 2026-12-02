// Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0. See NOTICE.md.
//
// Pure silhouette math for analyze_surface(mode='silhouette'): no SolidWorks, no System.Drawing, so it
// can be unit-tested anywhere. A silhouette is a bool[w,h] mask, x to the right, y DOWN (row 0 = top).
//
// Method (stated in every result):
//   model     : face tessellation projected onto the view plane and scan-filled.
//   reference : grayscale -> Otsu threshold -> background = the class that owns most border pixels ->
//               largest 4-connected foreground component -> cropped to its box.
//   compare   : reference scaled to the model's WIDTH (the length is the shared scale), both masks
//               column-span filled (outline compare, robust to holes/reflections), vertical alignment
//               bottom or centre (the better IoU wins), optional horizontal mirror (the better wins).
//               Station deviations = top/bottom edge differences converted to mm with the model scale.
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace CurvexExecution.Services
{
    internal static class SilhouetteCore
    {
        // ---------------------------------------------------------------- projection
        // view -> (h, v) in model metres. v is "up" on screen.
        internal static bool Project(string view, double x, double y, double z, out double h, out double v)
        {
            switch (view)
            {
                case "front": h = x; v = y; return true;     // looking from +Z
                case "top": h = x; v = -z; return true;      // looking from +Y (SolidWorks Top view)
                case "right": h = -z; v = y; return true;    // looking from +X
                default: h = v = 0; return false;
            }
        }

        internal static string AxisName(string view)
        {
            return view == "right" ? "-z" : "x";
        }

        internal sealed class ModelMask
        {
            public bool[,] Mask;
            public int W, H;
            public double HMin, VMax, PxPerM;     // to convert pixels back to model coordinates
            public double WidthM, HeightM;
        }

        // tris: flat triangle list (x0,y0,z0,x1,...) in metres.
        internal static ModelMask Rasterize(List<float[]> tris, string view, int resolution)
        {
            double hMin = double.MaxValue, hMax = double.MinValue, vMin = double.MaxValue, vMax = double.MinValue;
            var pts = new List<double[]>();
            foreach (var t in tris)
            {
                if (t == null) continue;
                int n = t.Length / 9;
                for (int i = 0; i < n; i++)
                {
                    var tri = new double[6];
                    for (int k = 0; k < 3; k++)
                    {
                        double h, v;
                        Project(view, t[i * 9 + k * 3], t[i * 9 + k * 3 + 1], t[i * 9 + k * 3 + 2], out h, out v);
                        tri[k * 2] = h; tri[k * 2 + 1] = v;
                        if (h < hMin) hMin = h; if (h > hMax) hMax = h;
                        if (v < vMin) vMin = v; if (v > vMax) vMax = v;
                    }
                    pts.Add(tri);
                }
            }
            if (pts.Count == 0 || hMax <= hMin || vMax <= vMin) return null;
            double wM = hMax - hMin, hM = vMax - vMin;
            double scale = (resolution - 1) / Math.Max(wM, hM);
            int W = Math.Max(2, (int)Math.Ceiling(wM * scale) + 1), H = Math.Max(2, (int)Math.Ceiling(hM * scale) + 1);
            var m = new bool[W, H];
            foreach (var tri in pts)
            {
                double x0 = (tri[0] - hMin) * scale, y0 = (vMax - tri[1]) * scale;
                double x1 = (tri[2] - hMin) * scale, y1 = (vMax - tri[3]) * scale;
                double x2 = (tri[4] - hMin) * scale, y2 = (vMax - tri[5]) * scale;
                FillTriangle(m, W, H, x0, y0, x1, y1, x2, y2);
            }
            return new ModelMask { Mask = m, W = W, H = H, HMin = hMin, VMax = vMax, PxPerM = scale, WidthM = wM, HeightM = hM };
        }

        private static void FillTriangle(bool[,] m, int W, int H, double x0, double y0, double x1, double y1, double x2, double y2)
        {
            int minX = Math.Max(0, (int)Math.Floor(Math.Min(x0, Math.Min(x1, x2))));
            int maxX = Math.Min(W - 1, (int)Math.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
            int minY = Math.Max(0, (int)Math.Floor(Math.Min(y0, Math.Min(y1, y2))));
            int maxY = Math.Min(H - 1, (int)Math.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
            double area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (Math.Abs(area) < 1e-12)
            {
                // degenerate (edge-on) triangle: still mark its pixels so thin walls are not lost
                for (int i = 0; i <= 8; i++)
                {
                    double s = i / 8.0;
                    Mark(m, W, H, x0 + (x1 - x0) * s, y0 + (y1 - y0) * s);
                    Mark(m, W, H, x1 + (x2 - x1) * s, y1 + (y2 - y1) * s);
                }
                return;
            }
            for (int y = minY; y <= maxY; y++)
                for (int x = minX; x <= maxX; x++)
                {
                    double px = x + 0.5, py = y + 0.5;
                    double w0 = (x1 - px) * (y2 - py) - (x2 - px) * (y1 - py);
                    double w1 = (x2 - px) * (y0 - py) - (x0 - px) * (y2 - py);
                    double w2 = (x0 - px) * (y1 - py) - (x1 - px) * (y0 - py);
                    bool inside = (w0 >= 0 && w1 >= 0 && w2 >= 0) || (w0 <= 0 && w1 <= 0 && w2 <= 0);
                    if (inside) m[x, y] = true;
                }
            Mark(m, W, H, x0, y0); Mark(m, W, H, x1, y1); Mark(m, W, H, x2, y2);
        }

        private static void Mark(bool[,] m, int W, int H, double x, double y)
        {
            int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
            if (ix >= 0 && ix < W && iy >= 0 && iy < H) m[ix, iy] = true;
        }

        // ---------------------------------------------------------------- reference segmentation
        internal sealed class RefMask
        {
            public bool[,] Mask; public int W, H;
            public int Threshold; public double ForegroundShare, ComponentShare;
            public int ImageW, ImageH;
        }

        // gray: [w,h] 0..255
        internal static RefMask Segment(byte[,] gray, int w, int h)
        {
            var hist = new int[256];
            for (int x = 0; x < w; x++) for (int y = 0; y < h; y++) hist[gray[x, y]]++;
            int t = Otsu(hist, w * h);
            // background = class owning most border pixels
            int borderDark = 0, borderTotal = 0;
            for (int x = 0; x < w; x++) { borderTotal += 2; if (gray[x, 0] <= t) borderDark++; if (gray[x, h - 1] <= t) borderDark++; }
            for (int y = 0; y < h; y++) { borderTotal += 2; if (gray[0, y] <= t) borderDark++; if (gray[w - 1, y] <= t) borderDark++; }
            bool backgroundIsDark = borderDark * 2 > borderTotal;
            var fg = new bool[w, h];
            int fgCount = 0;
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                {
                    bool dark = gray[x, y] <= t;
                    fg[x, y] = backgroundIsDark ? !dark : dark;
                    if (fg[x, y]) fgCount++;
                }
            // largest 4-connected component
            var label = new int[w, h];
            int best = 0, bestSize = 0, cur = 0;
            var stack = new Stack<int>();
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                {
                    if (!fg[x, y] || label[x, y] != 0) continue;
                    cur++; int size = 0;
                    stack.Push(x * h + y); label[x, y] = cur;
                    while (stack.Count > 0)
                    {
                        int q = stack.Pop(); int qx = q / h, qy = q % h; size++;
                        if (qx > 0 && fg[qx - 1, qy] && label[qx - 1, qy] == 0) { label[qx - 1, qy] = cur; stack.Push((qx - 1) * h + qy); }
                        if (qx < w - 1 && fg[qx + 1, qy] && label[qx + 1, qy] == 0) { label[qx + 1, qy] = cur; stack.Push((qx + 1) * h + qy); }
                        if (qy > 0 && fg[qx, qy - 1] && label[qx, qy - 1] == 0) { label[qx, qy - 1] = cur; stack.Push(qx * h + qy - 1); }
                        if (qy < h - 1 && fg[qx, qy + 1] && label[qx, qy + 1] == 0) { label[qx, qy + 1] = cur; stack.Push(qx * h + qy + 1); }
                    }
                    if (size > bestSize) { bestSize = size; best = cur; }
                }
            if (bestSize == 0) return null;
            int x0 = w, x1 = -1, y0 = h, y1 = -1;
            for (int x = 0; x < w; x++)
                for (int y = 0; y < h; y++)
                    if (label[x, y] == best) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
            int cw = x1 - x0 + 1, ch = y1 - y0 + 1;
            var crop = new bool[cw, ch];
            for (int x = 0; x < cw; x++) for (int y = 0; y < ch; y++) crop[x, y] = label[x + x0, y + y0] == best;
            return new RefMask
            {
                Mask = crop, W = cw, H = ch, Threshold = t, ImageW = w, ImageH = h,
                ForegroundShare = fgCount / (double)(w * h),
                ComponentShare = fgCount == 0 ? 0 : bestSize / (double)fgCount
            };
        }

        private static int Otsu(int[] hist, int total)
        {
            double sum = 0; for (int i = 0; i < 256; i++) sum += i * (double)hist[i];
            double sumB = 0, wB = 0, best = -1; int t = 127;
            for (int i = 0; i < 256; i++)
            {
                wB += hist[i]; if (wB == 0) continue;
                double wF = total - wB; if (wF == 0) break;
                sumB += i * (double)hist[i];
                double mB = sumB / wB, mF = (sum - sumB) / wF;
                double between = wB * wF * (mB - mF) * (mB - mF);
                if (between > best) { best = between; t = i; }
            }
            return t;
        }

        // ---------------------------------------------------------------- comparison
        internal static bool[,] CropToBox(bool[,] m, int W, int H, out int cw, out int ch, out int ox, out int oy)
        {
            int x0 = W, x1 = -1, y0 = H, y1 = -1;
            for (int x = 0; x < W; x++) for (int y = 0; y < H; y++) if (m[x, y]) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
            if (x1 < 0) { cw = ch = ox = oy = 0; return null; }
            cw = x1 - x0 + 1; ch = y1 - y0 + 1; ox = x0; oy = y0;
            var c = new bool[cw, ch];
            for (int x = 0; x < cw; x++) for (int y = 0; y < ch; y++) c[x, y] = m[x + x0, y + y0];
            return c;
        }

        private static bool[,] Resample(bool[,] src, int sw, int sh, int dw, int dh, bool mirror)
        {
            var d = new bool[dw, dh];
            for (int x = 0; x < dw; x++)
            {
                int sx = Math.Min(sw - 1, (int)((x + 0.5) * sw / dw));
                if (mirror) sx = sw - 1 - sx;
                for (int y = 0; y < dh; y++)
                {
                    int sy = Math.Min(sh - 1, (int)((y + 0.5) * sh / dh));
                    d[x, y] = src[sx, sy];
                }
            }
            return d;
        }

        // top/bottom row per column, -1 if empty
        private static void Spans(bool[,] m, int W, int H, out int[] top, out int[] bot)
        {
            top = new int[W]; bot = new int[W];
            for (int x = 0; x < W; x++)
            {
                top[x] = -1; bot[x] = -1;
                for (int y = 0; y < H; y++) if (m[x, y]) { top[x] = y; break; }
                for (int y = H - 1; y >= 0; y--) if (m[x, y]) { bot[x] = y; break; }
            }
        }

        internal sealed class CompareResult
        {
            public JObject Json;
            public bool[,] ModelCanvas, RefCanvas;   // column-span filled, aligned, same size
            public int CanvasW, CanvasH;
        }

        // model: cropped model mask (cw x ch) at pxPerMm; refm: cropped reference mask.
        internal static CompareResult Compare(bool[,] model, int mw, int mh, double mmPerPx, bool[,] refm, int rw, int rh,
                                              double modelHMinMm, string axis, int stations, bool allowMirror)
        {
            int rh2 = Math.Max(1, (int)Math.Round(rh * (double)mw / rw));
            int[] mTop, mBot; Spans(model, mw, mh, out mTop, out mBot);
            CompareResult best = null; double bestIou = -1;
            foreach (bool mirror in allowMirror ? new[] { false, true } : new[] { false })
            {
                var r2 = Resample(refm, rw, rh, mw, rh2, mirror);
                int[] rTop, rBot; Spans(r2, mw, rh2, out rTop, out rBot);
                foreach (string align in new[] { "bottom", "center" })
                {
                    int H = Math.Max(mh, rh2);
                    // offsets so both sit in a canvas of height H
                    int mOff, rOff;
                    if (align == "bottom") { mOff = H - mh; rOff = H - rh2; }
                    else { mOff = (H - mh) / 2; rOff = (H - rh2) / 2; }
                    var A = new bool[mw, H]; var B = new bool[mw, H];
                    long inter = 0, uni = 0;
                    for (int x = 0; x < mw; x++)
                    {
                        for (int y = 0; y < H; y++)
                        {
                            bool a = mTop[x] >= 0 && y >= mTop[x] + mOff && y <= mBot[x] + mOff;
                            bool b = rTop[x] >= 0 && y >= rTop[x] + rOff && y <= rBot[x] + rOff;
                            A[x, y] = a; B[x, y] = b;
                            if (a && b) inter++; if (a || b) uni++;
                        }
                    }
                    double iou = uni == 0 ? 0 : inter / (double)uni;
                    if (iou <= bestIou) continue;
                    bestIou = iou;
                    // station deviations
                    var devs = new List<JObject>();
                    var topArr = new JArray(); var botArr = new JArray();
                    for (int s = 0; s < stations; s++)
                    {
                        int x = Math.Min(mw - 1, (int)((s + 0.5) * mw / stations));
                        double pct = Math.Round((x + 0.5) * 100.0 / mw, 1);
                        if (mTop[x] < 0 || rTop[x] < 0)
                        {
                            topArr.Add(null); botArr.Add(null);
                            devs.Add(new JObject { ["station_pct"] = pct, ["edge"] = mTop[x] < 0 ? "model_missing" : "reference_missing", ["dev_mm"] = 999.0 });
                            continue;
                        }
                        // positive = model edge is HIGHER (further up) than the reference edge
                        double dTop = ((rTop[x] + rOff) - (mTop[x] + mOff)) * mmPerPx;
                        double dBot = ((rBot[x] + rOff) - (mBot[x] + mOff)) * mmPerPx;
                        topArr.Add(Math.Round(dTop, 2)); botArr.Add(Math.Round(dBot, 2));
                        double modelCoord = Math.Round(modelHMinMm + (x + 0.5) * mmPerPx, 1);
                        devs.Add(new JObject { ["station_pct"] = pct, ["edge"] = "top", ["dev_mm"] = Math.Round(dTop, 2), ["model_" + axis + "_mm"] = modelCoord });
                        devs.Add(new JObject { ["station_pct"] = pct, ["edge"] = "bottom", ["dev_mm"] = Math.Round(dBot, 2), ["model_" + axis + "_mm"] = modelCoord });
                    }
                    devs.Sort((p, q) => Math.Abs(q.Value<double>("dev_mm")).CompareTo(Math.Abs(p.Value<double>("dev_mm"))));
                    var worst = new JArray();
                    foreach (var d in devs.GetRange(0, Math.Min(5, devs.Count)))
                    {
                        if (Math.Abs(d.Value<double>("dev_mm")) < 0.1) continue;   // nothing to fix there — no tokens spent on it
                        double v = d.Value<double>("dev_mm");
                        if (v < 999) d["meaning"] = $"model {d.Value<string>("edge")} edge is {Math.Abs(v):0.0} mm {(v >= 0 ? "HIGHER" : "LOWER")} than the reference";
                        else d["dev_mm"] = null;
                        worst.Add(d);
                    }
                    double lengthMm = mw * mmPerPx;
                    var json = new JObject
                    {
                        ["iou"] = Math.Round(iou, 4),
                        ["mirrored"] = mirror,
                        ["alignment"] = align,
                        ["aspect"] = new JObject
                        {
                            ["model_h_over_w"] = Math.Round(mh / (double)mw, 4),
                            ["reference_h_over_w"] = Math.Round(rh / (double)rw, 4),
                            ["height_error_mm"] = Math.Round((rh / (double)rw - mh / (double)mw) * lengthMm, 2),
                            ["meaning"] = "positive height_error_mm = the reference is TALLER than the model at the same length"
                        },
                        ["worst_deviations"] = worst,
                        ["stations"] = new JObject { ["count"] = stations, ["top_dev_mm"] = topArr, ["bottom_dev_mm"] = botArr,
                                                     ["sign"] = "positive = model edge higher than reference" }
                    };
                    best = new CompareResult { Json = json, ModelCanvas = A, RefCanvas = B, CanvasW = mw, CanvasH = H };
                }
            }
            return best;
        }
    }
}
