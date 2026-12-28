using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MicroApp
{
    /// <summary>A line of text on the page. X0..X1 hugs the letters, Left..Right is how far it may be read.</summary>
    sealed class OcrBox
    {
        public double X0, Y0, X1, Y1, Left, Right;
        public double W { get { return X1 - X0; } }
        public double H { get { return Y1 - Y0; } }
        public double Middle { get { return (Y0 + Y1) / 2; } }
    }

    /// <summary>Finds the lines of text on a page, its tilt, and the order to read the lines in.</summary>
    sealed class OcrLineFinder : IDisposable
    {
        static readonly float[] Mean = { 0.485f, 0.456f, 0.406f }, Std = { 0.229f, 0.224f, 0.225f };
        readonly InferenceSession _session;

        public OcrLineFinder(string model) { _session = LocalOcr.Open(model); }

        public void Dispose() { _session.Dispose(); }

        sealed class Map
        {
            public int W, H;
            public float[] Text, Gap;
        }

        /// <param name="side">Longest side to look at; 0 = the usual size for a page.</param>
        Map Look(OcrImage g, int side)
        {
            int m = Math.Max(g.W, g.H);
            if (side == 0) side = m > 1900 ? 1600 : 1280;
            double r = Math.Min(side / (double)m, Math.Max(1.0, Math.Min(3.0, 180.0 / Math.Min(g.W, g.H))));
            int w = Math.Max(32, (int)Math.Round(g.W * r / 32) * 32), h = Math.Max(32, (int)Math.Round(g.H * r / 32) * 32);
            OcrImage s = g.Resize(w, h, r < 1);
            var x = new float[3 * w * h];
            for (int c = 0; c < 3; c++)
                for (int i = 0, o = c * w * h; i < w * h; i++) x[o + i] = (s.D[i] / 255f - Mean[c]) / Std[c];
            using (var result = _session.Run(new[] { NamedOnnxValue.CreateFromTensor("image", new DenseTensor<float>(x, new[] { 1, 3, h, w })) }))
            {
                return new Map
                {
                    W = w,
                    H = h,
                    Text = result.First(v => v.Name == "prob").AsEnumerable<float>().ToArray(),
                    Gap = result.First(v => v.Name == "sep").AsEnumerable<float>().ToArray()
                };
            }
        }

        /// <summary>Tilt in degrees; <paramref name="sideways"/> when the lines run up and down.</summary>
        public double Tilt(OcrImage flat, out bool sideways)
        {
            Map m = Look(flat, 960);
            int[] label;
            List<OcrImage.Blob> blobs = OcrImage.Blobs(m.Text.Select(v => v > 0.3f).ToArray(), m.W, m.H, out label);
            int n = blobs.Count + 1;
            double[] sx = new double[n], sy = new double[n], xx = new double[n], yy = new double[n], xy = new double[n];
            for (int y = 0, i = 0; y < m.H; y++)
                for (int x = 0; x < m.W; x++, i++)
                {
                    int l = label[i];
                    if (l == 0) continue;
                    sx[l] += x; sy[l] += y; xx[l] += (double)x * x; yy[l] += (double)y * y; xy[l] += (double)x * y;
                }
            var lines = new List<KeyValuePair<double, double>>();   // angle, length
            for (int l = 1; l < n; l++)
            {
                double a = blobs[l - 1].Area, cx = xx[l] / a - sx[l] * sx[l] / a / a, cy = yy[l] / a - sy[l] * sy[l] / a / a, cc = xy[l] / a - sx[l] * sy[l] / a / a;
                double d = Math.Sqrt((cx - cy) * (cx - cy) + 4 * cc * cc), major = (cx + cy + d) / 2, minor = Math.Max(1e-6, (cx + cy - d) / 2);
                double length = Math.Sqrt(12 * major), thick = Math.Sqrt(12 * minor);
                if (thick < 1.5 || length < 4 * thick) continue;
                lines.Add(new KeyValuePair<double, double>(0.5 * Math.Atan2(2 * cc, cx - cy) * 180 / Math.PI, length));
            }
            sideways = lines.Count > 0 && lines.Where(v => Math.Abs(v.Key) > 45).Sum(v => v.Value) > 0.6 * lines.Sum(v => v.Value);
            if (sideways || lines.Count == 0) return 0;
            lines = lines.Where(v => Math.Abs(v.Key) <= 45).OrderBy(v => v.Key).ToList();
            double half = lines.Sum(v => v.Value) / 2;
            foreach (var v in lines) if ((half -= v.Value) <= 0) return v.Key;
            return 0;
        }

        public List<OcrBox> Find(OcrImage flat, int side)
        {
            Map m = Look(flat, side);
            double sx = flat.W / (double)m.W, sy = flat.H / (double)m.H;
            var eff = new float[m.Text.Length];
            for (int i = 0; i < eff.Length; i++) eff[i] = m.Text[i] * Math.Max(0, Math.Min(1, 1 - 0.65f * m.Gap[i]));

            int[] label;
            List<OcrImage.Blob> blobs = OcrImage.Blobs(eff.Select(v => v > 0.34f).ToArray(), m.W, m.H, out label);
            var flatOnes = blobs.Where(b => b.W > 2.2 * b.H).Select(b => (double)b.H).ToList();
            double typical = flatOnes.Count > 4 ? Median(flatOnes) : 0;
            var found = new List<OcrBox>();

            Action<int[], int, OcrImage.Blob, int, int, int, int> add = null;
            add = (lab, stride, b, id, ox, oy, deep) =>
            {
                if (typical > 0 && b.H > 1.8 * typical && deep < 4)
                {
                    // two lines grown together: cut again, more strictly
                    var part = new bool[b.W * b.H];
                    for (int y = 0; y < b.H; y++)
                        for (int x = 0; x < b.W; x++)
                            part[y * b.W + x] = lab[(b.Y + y) * stride + b.X + x] == id && eff[(oy + b.Y + y) * m.W + ox + b.X + x] > 0.45 + 0.12 * deep;
                    int[] inner;
                    var all = OcrImage.Blobs(part, b.W, b.H, out inner);
                    var sub = Enumerable.Range(0, all.Count).Where(k => all[k].W >= 6).ToList();
                    if (sub.Count > 1 || (deep < 3 && sub.Count > 0))
                    {
                        foreach (int k in sub) add(inner, b.W, all[k], k + 1, ox + b.X, oy + b.Y, deep + 1);
                        return;
                    }
                }
                if (b.W < 5 || b.H < 3) return;
                double sum = 0;
                for (int y = 0; y < b.H; y++)
                    for (int x = 0; x < b.W; x++)
                        if (lab[(b.Y + y) * stride + b.X + x] == id) sum += m.Text[(oy + b.Y + y) * m.W + ox + b.X + x];
                if (sum / b.Area < 0.44) return;
                double ex = Math.Min(b.W * 0.06, b.H * 0.6), ey = b.H * 0.425, px = ox + b.X, py = oy + b.Y;
                found.Add(new OcrBox
                {
                    X0 = Math.Max(0, (px - ex) * sx), Y0 = Math.Max(0, (py - ey) * sy),
                    X1 = Math.Min(flat.W, (px + b.W + ex) * sx), Y1 = Math.Min(flat.H, (py + b.H + ey) * sy)
                });
            };
            for (int k = 0; k < blobs.Count; k++) add(label, m.W, blobs[k], k + 1, 0, 0, 0);

            List<OcrBox> boxes = SplitRows(Merge(found), flat);
            Widen(boxes, flat.W);
            return boxes;
        }

        public static double Median(IEnumerable<double> values)
        {
            var v = values.OrderBy(x => x).ToList();
            return v.Count == 0 ? 0 : v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
        }

        static double Overlap(double a0, double a1, double b0, double b1) { return Math.Min(a1, b1) - Math.Max(a0, b0); }

        /// <summary>Joins pieces of one line cut at a small gap; drops boxes inside other boxes.</summary>
        static List<OcrBox> Merge(List<OcrBox> boxes)
        {
            var keep = new List<OcrBox>();
            foreach (OcrBox r in boxes.OrderByDescending(b => b.W * b.H))
                if (!keep.Any(k => Math.Max(0, Overlap(r.X0, r.X1, k.X0, k.X1)) * Math.Max(0, Overlap(r.Y0, r.Y1, k.Y0, k.Y1)) > 0.8 * r.W * r.H)) keep.Add(r);
            for (bool again = true; again;)
            {
                again = false;
                for (int i = 0; i < keep.Count && !again; i++)
                    for (int j = i + 1; j < keep.Count; j++)
                    {
                        OcrBox p = keep[i], q = keep[j];
                        double low = Math.Min(p.H, q.H);
                        if (Overlap(p.Y0, p.Y1, q.Y0, q.Y1) <= 0.65 * low || Math.Max(p.H, q.H) >= 1.6 * low || -Overlap(p.X0, p.X1, q.X0, q.X1) >= 0.35 * low) continue;
                        p.X0 = Math.Min(p.X0, q.X0); p.Y0 = Math.Min(p.Y0, q.Y0); p.X1 = Math.Max(p.X1, q.X1); p.Y1 = Math.Max(p.Y1, q.Y1);
                        keep.RemoveAt(j);
                        again = true;
                        break;
                    }
            }
            return keep;
        }

        /// <summary>Cuts boxes that hold two or more tightly set lines at the empty rows between them.</summary>
        static List<OcrBox> SplitRows(List<OcrBox> boxes, OcrImage flat)
        {
            var o = new List<OcrBox>();
            double typical = Median(boxes.Select(b => b.H));
            foreach (OcrBox b in boxes)
            {
                int x0 = (int)b.X0, y0 = (int)b.Y0, w = (int)b.X1 - x0, h = (int)b.Y1 - y0;
                var bands = new List<int[]>();
                for (int y = 0; y < h; y++)
                {
                    bool ink = false;
                    for (int x = 0; x < w && !ink; x++) ink = flat.D[(y0 + y) * flat.W + x0 + x] < 150;
                    if (!ink) continue;
                    if (bands.Count > 0 && bands[bands.Count - 1][1] == y) bands[bands.Count - 1][1]++;
                    else bands.Add(new[] { y, y + 1 });
                }
                int top = bands.Count == 0 ? 0 : bands.Max(t => t[1] - t[0]);
                var big = bands.Where(t => t[1] - t[0] >= Math.Max(6, Math.Max(0.5 * top, 0.3 * typical))).ToList();
                if (big.Count < 2 || w < 3 * top) { o.Add(b); continue; }
                foreach (int[] t in bands.Where(t => !big.Contains(t)).ToList())
                {
                    // dots, accents and vowel signs go with the nearest line
                    int[] near = big.OrderBy(g => Math.Max(g[0] - t[1], t[0] - g[1])).First();
                    near[0] = Math.Min(near[0], t[0]);
                    near[1] = Math.Max(near[1], t[1]);
                }
                for (int k = 0; k < big.Count; k++)
                {
                    int u = big[k][0], v = big[k][1], l = w, r = 0;
                    for (int y = u; y < v; y++)
                        for (int x = 0; x < w; x++)
                            if (flat.D[(y0 + y) * flat.W + x0 + x] < 150) { l = Math.Min(l, x); r = Math.Max(r, x + 1); }
                    double a = k > 0 ? (big[k - 1][1] + u) / 2.0 : Math.Max(0, u - 0.12 * (v - u));
                    double z = k + 1 < big.Count ? (v + big[k + 1][0]) / 2.0 : Math.Min(h, v + 0.12 * (v - u));
                    o.Add(new OcrBox { X0 = x0 + l, X1 = x0 + r, Y0 = y0 + a, Y1 = y0 + z });
                }
            }
            return o;
        }

        /// <summary>
        /// The line finder stops short of the first and last letters, so a line may be read a
        /// little further on both sides - but not past the middle of the gap to its neighbour.
        /// </summary>
        static void Widen(List<OcrBox> boxes, int width)
        {
            foreach (OcrBox r in boxes)
            {
                double h = r.H, l = r.X0 - 1.3 * h, e = r.X1 + 1.3 * h;
                foreach (OcrBox q in boxes)
                {
                    if (q == r || Overlap(r.Y0, r.Y1, q.Y0, q.Y1) < 0.3 * Math.Min(h, q.H)) continue;
                    if (q.X1 <= r.X0 + 0.3 * h) l = Math.Max(l, (q.X1 + r.X0) / 2);
                    if (q.X0 >= r.X1 - 0.3 * h) e = Math.Min(e, (q.X0 + r.X1) / 2);
                }
                r.Left = Math.Max(0, Math.Min(l, r.X0));
                r.Right = Math.Min(width, Math.Max(e, r.X1));
            }
        }

        /// <summary>Stretches boxes up and down to take in all of every letter they already hold most of.</summary>
        public static void Fit(List<OcrBox> boxes, OcrImage flat)
        {
            int[] label;
            var blobs = OcrImage.Blobs(flat.Darker(140), flat.W, flat.H, out label).Where(b => b.Area > 3).ToList();
            double typical = Median(boxes.Select(b => b.H));
            foreach (OcrBox r in boxes)
            {
                double h = Math.Max(r.H, 0.8 * typical), top = double.MaxValue, bottom = double.MinValue;
                foreach (OcrImage.Blob b in blobs)
                {
                    if (b.X + b.W <= r.X0 - 0.3 * h || b.X >= r.X1 + 0.3 * h || b.Y + b.H <= r.Y0 || b.Y >= r.Y1 || b.H >= 2.2 * h) continue;
                    if (Overlap(b.Y, b.Y + b.H, r.Y0, r.Y1) <= 0.45 * b.H) continue;
                    top = Math.Min(top, b.Y);
                    bottom = Math.Max(bottom, b.Y + b.H);
                }
                if (bottom < top) continue;
                double t = Math.Max(top - 0.06 * h, r.Y0 - 0.5 * h), u = Math.Min(bottom + 0.06 * h, r.Y1 + 0.5 * h);
                r.Y0 = Math.Max(0, Math.Min(r.Y0, t));
                r.Y1 = Math.Min(flat.H, Math.Max(r.Y1, u));
            }
        }

        // ---------------------------------------------------------------- reading order

        /// <summary>Blocks of rows of boxes: columns one after the other, a heading before the columns under it.</summary>
        public static List<List<List<OcrBox>>> Order(List<OcrBox> boxes)
        {
            var o = new List<List<List<OcrBox>>>();
            if (boxes.Count > 0) Cut(boxes, Median(boxes.Select(b => b.H)), 0, o);
            return o;
        }

        static List<double> Gaps(IEnumerable<OcrBox> items, bool across, double need)
        {
            var cuts = new List<double>();
            double end = double.NaN;
            foreach (OcrBox b in items.OrderBy(b => across ? b.X0 : b.Y0))
            {
                double s = across ? b.X0 : b.Y0, e = across ? b.X1 : b.Y1;
                if (!double.IsNaN(end) && s - end > need) cuts.Add((s + end) / 2);
                end = double.IsNaN(end) ? e : Math.Max(end, e);
            }
            return cuts;
        }

        static List<List<OcrBox>> Rows(IEnumerable<OcrBox> items, double typical)
        {
            var o = new List<List<OcrBox>>();
            foreach (OcrBox r in items.OrderBy(b => b.Middle))
            {
                List<OcrBox> q = o.LastOrDefault();
                if (q != null && r.Middle < q.Average(k => k.Middle) + 0.45 * typical &&
                    q.All(k => Overlap(r.X0, r.X1, k.X0, k.X1) < 0.25 * Math.Min(r.W, k.W))) q.Add(r);
                else o.Add(new List<OcrBox> { r });
            }
            return o.Select(q => q.OrderBy(b => b.X0).ToList()).ToList();
        }

        /// <summary>A real column gutter has several wide lines on both sides; otherwise it is a table or a numbered list.</summary>
        static bool Columns(List<OcrBox> items, double typical, out List<OcrBox> left, out List<OcrBox> right)
        {
            foreach (double x in Gaps(items, true, 0.6 * typical))
            {
                left = items.Where(b => b.X1 <= x + 1).ToList();
                right = items.Where(b => b.X1 > x + 1).ToList();
                if (Math.Min(Rows(left, typical).Count, Rows(right, typical).Count) >= 3 &&
                    Math.Min(Median(left.Select(b => b.W)), Median(right.Select(b => b.W))) > 5 * typical) return true;
            }
            left = right = null;
            return false;
        }

        static void Cut(List<OcrBox> items, double typical, int depth, List<List<List<OcrBox>>> o)
        {
            if (items.Count > 3 && depth < 12)
            {
                List<OcrBox> a, b, l, r;
                if (Columns(items, typical, out l, out r))
                {
                    Cut(l, typical, depth + 1, o);
                    Cut(r, typical, depth + 1, o);
                    return;
                }
                foreach (double y in Gaps(items, false, -0.35 * typical))
                {
                    a = items.Where(k => k.Middle < y).ToList();
                    b = items.Where(k => k.Middle >= y).ToList();
                    if (a.Count == 0 || b.Count == 0) continue;
                    if ((a.Count > 5 && Columns(a, typical, out l, out r)) || (b.Count > 5 && Columns(b, typical, out l, out r)))
                    {
                        Cut(a, typical, depth + 1, o);
                        Cut(b, typical, depth + 1, o);
                        return;
                    }
                }
            }
            o.Add(Rows(items, typical));
        }
    }
}
