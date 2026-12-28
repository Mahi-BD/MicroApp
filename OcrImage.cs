using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MicroApp
{
    /// <summary>
    /// An 8-bit grey picture and the few image operations the built-in text recognition
    /// needs. Plain array maths: no GDI+ and no imaging library.
    /// </summary>
    sealed class OcrImage
    {
        public readonly int W, H;
        public readonly byte[] D;

        public OcrImage(int w, int h, byte[] data = null)
        {
            W = w;
            H = h;
            D = data ?? new byte[w * h];
        }

        /// <summary>One 8-connected group of marked pixels.</summary>
        public sealed class Blob
        {
            public int X, Y, W, H, Area;
        }

        // ---------------------------------------------------------------- geometry

        public OcrImage Crop(int x0, int y0, int x1, int y1)
        {
            x0 = Math.Max(0, Math.Min(W - 1, x0));
            y0 = Math.Max(0, Math.Min(H - 1, y0));
            x1 = Math.Max(x0 + 1, Math.Min(W, x1));
            y1 = Math.Max(y0 + 1, Math.Min(H, y1));
            var o = new OcrImage(x1 - x0, y1 - y0);
            for (int y = 0; y < o.H; y++) Buffer.BlockCopy(D, (y + y0) * W + x0, o.D, y * o.W, o.W);
            return o;
        }

        public OcrImage Invert()
        {
            var o = new OcrImage(W, H);
            for (int i = 0; i < D.Length; i++) o.D[i] = (byte)(255 - D[i]);
            return o;
        }

        public OcrImage Turn180()
        {
            var o = new OcrImage(W, H);
            for (int i = 0; i < D.Length; i++) o.D[D.Length - 1 - i] = D[i];
            return o;
        }

        public OcrImage TurnClockwise()
        {
            var o = new OcrImage(H, W);
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++) o.D[x * H + (H - 1 - y)] = D[y * W + x];
            return o;
        }

        /// <summary>Turns the picture by a small angle (degrees, counter-clockwise) on a canvas that keeps every corner.</summary>
        public OcrImage Rotate(double degrees)
        {
            double a = Math.Cos(degrees * Math.PI / 180), b = Math.Sin(degrees * Math.PI / 180);
            int w = (int)(H * Math.Abs(b) + W * Math.Abs(a)), h = (int)(H * Math.Abs(a) + W * Math.Abs(b));
            byte fill = (byte)Percentile(80);
            var o = new OcrImage(w, h);
            Parallel.For(0, h, y =>
            {
                double dy = y - h / 2.0;
                for (int x = 0; x < w; x++)
                {
                    double dx = x - w / 2.0;
                    o.D[y * w + x] = Sample(a * dx - b * dy + W / 2.0, b * dx + a * dy + H / 2.0, fill);
                }
            });
            return o;
        }

        byte Sample(double sx, double sy, byte fill)
        {
            int ix = (int)Math.Floor(sx), iy = (int)Math.Floor(sy);
            if (ix < -1 || iy < -1 || ix > W || iy > H) return fill;
            double fx = sx - ix, fy = sy - iy, v = 0;
            for (int j = -1; j <= 2; j++)
            {
                double r = 0;
                for (int i = -1; i <= 2; i++)
                {
                    int x = ix + i, y = iy + j;
                    r += Cubic(i - fx) * (x < 0 || y < 0 || x >= W || y >= H ? fill : D[y * W + x]);
                }
                v += r * Cubic(j - fy);
            }
            return Clip(v);
        }

        static byte Clip(double v) { return v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + 0.5); }

        static double Cubic(double t)
        {
            const double A = -0.75;
            t = Math.Abs(t);
            if (t <= 1) return ((A + 2) * t - (A + 3)) * t * t + 1;
            return t < 2 ? ((A * t - 5 * A) * t + 8 * A) * t - 4 * A : 0;
        }

        /// <summary>For every output pixel: the first source pixel and the weights of the ones from there on.</summary>
        static void Weights(int from, int to, bool average, out int[] first, out float[][] weights)
        {
            first = new int[to];
            weights = new float[to][];
            double s = from / (double)to;
            for (int i = 0; i < to; i++)
            {
                if (average)
                {
                    double a = i * s, b = Math.Min(from, a + s);
                    int p = (int)a, q = Math.Min(from, (int)Math.Ceiling(b - 1e-9));
                    var w = new float[Math.Max(1, q - p)];
                    for (int k = 0; k < w.Length; k++) w[k] = (float)((Math.Min(b, p + k + 1) - Math.Max(a, p + k)) / (b - a));
                    first[i] = p;
                    weights[i] = w;
                }
                else
                {
                    double c = (i + 0.5) * s - 0.5;
                    int p = (int)Math.Floor(c);
                    first[i] = p - 1;
                    weights[i] = new[] { (float)Cubic(p - 1 - c), (float)Cubic(p - c), (float)Cubic(p + 1 - c), (float)Cubic(p + 2 - c) };
                }
            }
        }

        /// <summary>Bicubic, or with <paramref name="average"/> the mean of the covered pixels (right for shrinking).</summary>
        public OcrImage Resize(int w, int h, bool average)
        {
            w = Math.Max(1, w);
            h = Math.Max(1, h);
            if (w == W && h == H) return this;
            int[] fx, fy;
            float[][] wx, wy;
            Weights(W, w, average && w <= W, out fx, out wx);
            Weights(H, h, average && h <= H, out fy, out wy);
            var mid = new float[w * H];
            Parallel.For(0, H, y =>
            {
                int row = y * W;
                for (int x = 0; x < w; x++)
                {
                    float v = 0;
                    float[] k = wx[x];
                    for (int i = 0; i < k.Length; i++) v += k[i] * D[row + Math.Max(0, Math.Min(W - 1, fx[x] + i))];
                    mid[y * w + x] = v;
                }
            });
            var o = new OcrImage(w, h);
            Parallel.For(0, h, y =>
            {
                var line = new float[w];
                float[] k = wy[y];
                for (int i = 0; i < k.Length; i++)
                {
                    int src = Math.Max(0, Math.Min(H - 1, fy[y] + i)) * w;
                    float f = k[i];
                    for (int x = 0; x < w; x++) line[x] += f * mid[src + x];
                }
                for (int x = 0; x < w; x++) o.D[y * w + x] = Clip(line[x]);
            });
            return o;
        }

        // ---------------------------------------------------------------- tone

        public double Percentile(double percent)
        {
            var n = new int[256];
            foreach (byte b in D) n[b]++;
            double want = percent / 100 * (D.Length - 1);
            long seen = 0;
            for (int i = 0; i < 256; i++)
            {
                seen += n[i];
                if (seen > want) return i;
            }
            return 255;
        }

        /// <summary>Highest value in a square window (white grows, ink goes away).</summary>
        public OcrImage Max(int size) { return Max(size, size); }

        public OcrImage Max(int sx, int sy)
        {
            var mid = new byte[D.Length];
            var o = new OcrImage(W, H);
            int rx = sx / 2, ry = sy / 2;
            Parallel.For(0, H, y =>
            {
                for (int x = 0; x < W; x++)
                {
                    byte m = 0;
                    for (int i = Math.Max(0, x - rx), e = Math.Min(W - 1, x - rx + sx - 1); i <= e; i++) if (D[y * W + i] > m) m = D[y * W + i];
                    mid[y * W + x] = m;
                }
            });
            Parallel.For(0, H, y =>
            {
                for (int j = Math.Max(0, y - ry), e = Math.Min(H - 1, y - ry + sy - 1); j <= e; j++)
                    for (int x = 0; x < W; x++) if (mid[j * W + x] > o.D[y * W + x]) o.D[y * W + x] = mid[j * W + x];
            });
            return o;
        }

        public OcrImage Median(int size)
        {
            var o = new OcrImage(W, H);
            int r = size / 2, half = size * size / 2;
            Parallel.For(0, H, () => new int[256], (y, state, n) =>
            {
                Array.Clear(n, 0, 256);
                int below = 0, m = 0;     // pixels darker than m, for the running median m
                for (int j = -r; j <= r; j++)
                    for (int i = -r; i <= r; i++) n[At(i, y + j)]++;
                for (int x = 0; x < W; x++)
                {
                    if (x > 0)
                    {
                        for (int j = -r; j <= r; j++)
                        {
                            int a = At(x - r - 1, y + j), b = At(x + r, y + j);
                            n[a]--;
                            if (a < m) below--;
                            n[b]++;
                            if (b < m) below++;
                        }
                    }
                    while (below > half) below -= n[--m];
                    while (below + n[m] <= half) below += n[m++];
                    o.D[y * W + x] = (byte)m;
                }
                return n;
            }, n => { });
            return o;
        }

        int At(int x, int y)
        {
            return D[(y < 0 ? 0 : y >= H ? H - 1 : y) * W + (x < 0 ? 0 : x >= W ? W - 1 : x)];
        }

        /// <summary>The paper without the ink: grow the white, then take the local median.</summary>
        OcrImage Paper(int grow, int median)
        {
            OcrImage p = Max(grow);
            if (median < 31 || Math.Min(W, H) < 150) return p.Median(median);
            // the paper changes slowly, so a quarter of the size gives the same answer much faster
            return p.Resize(Math.Max(1, W / 4), Math.Max(1, H / 4), true).Median(median / 4 | 1).Resize(W, H, false);
        }

        /// <summary>Evens out paper colour, shadows and stains, then stretches the contrast.</summary>
        public OcrImage Flatten()
        {
            int k = H < 150 ? Math.Min(101, Math.Max(15, (int)(Math.Min(W, H) * 0.9) | 1)) : 51;
            OcrImage bg = Paper(9, k);
            var o = new OcrImage(W, H);
            for (int i = 0; i < D.Length; i++) o.D[i] = bg.D[i] == 0 ? (byte)0 : Clip(255.0 * D[i] / bg.D[i]);
            double lo = o.Percentile(1), hi = o.Percentile(85);
            if (hi - lo < 20) return o;
            var map = new byte[256];
            for (int i = 0; i < 256; i++) map[i] = (byte)Math.Max(0, Math.Min(255, (i - lo) * 255 / (hi - lo)));
            for (int i = 0; i < o.D.Length; i++) o.D[i] = map[o.D[i]];
            return o;
        }

        /// <summary>Paints out table borders and ruled lines: thin, and much longer than any letter stroke.</summary>
        public OcrImage EraseRules(double lineHeight)
        {
            OcrImage flat = Flatten();
            var ink = new bool[D.Length];
            for (int i = 0; i < ink.Length; i++) ink[i] = flat.D[i] < 170;
            int lh = Math.Max(20, (int)lineHeight), tall = (int)(2.2 * lh), wide = 12 * lh, t = Math.Max(6, lh / 3);
            var rule = new OcrImage(W, H);
            bool any = false;
            for (int x = 0; x < W; x++)
                for (int y = 0; y < H;)
                {
                    int s = y;
                    while (y < H && ink[y * W + x]) y++;
                    if (y - s >= tall) { any = true; for (int j = s; j < y; j++) rule.D[j * W + x] = 255; }
                    if (y == s) y++;
                }
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W;)
                {
                    int s = x;
                    while (x < W && ink[y * W + x]) x++;
                    if (x - s >= wide) { any = true; for (int j = s; j < x; j++) rule.D[y * W + j] = 255; }
                    if (x == s) x++;
                }
            if (!any) return this;

            // pictures and coloured bands are not rules: leave out everything thicker than a stroke
            var sum = new int[(W + 1) * (H + 1)];
            for (int y = 0; y < H; y++)
                for (int x = 0, row = 0; x < W; x++)
                {
                    if (ink[y * W + x]) row++;
                    sum[(y + 1) * (W + 1) + x + 1] = sum[y * (W + 1) + x + 1] + row;
                }
            var solid = new OcrImage(W, H);
            for (int y = 0; y + t <= H; y++)
                for (int x = 0; x + t <= W; x++)
                    if (sum[(y + t) * (W + 1) + x + t] - sum[y * (W + 1) + x + t] - sum[(y + t) * (W + 1) + x] + sum[y * (W + 1) + x] == t * t)
                        solid.D[(y + t / 2) * W + x + t / 2] = 255;
            solid = solid.Max(t + 5);
            for (int i = 0; i < ink.Length; i++) if (solid.D[i] != 0) rule.D[i] = 0;

            rule = rule.Max(3);
            OcrImage bg = Paper(9, 31);
            var o = new OcrImage(W, H, (byte[])D.Clone());
            for (int i = 0; i < ink.Length; i++) if (rule.D[i] != 0) o.D[i] = bg.D[i];
            return o;
        }

        // ---------------------------------------------------------------- groups of pixels

        /// <summary>Numbers the 8-connected groups 1..n in <paramref name="label"/>; blob k is at index k - 1.</summary>
        public static List<Blob> Blobs(bool[] on, int w, int h, out int[] label)
        {
            label = new int[w * h];
            var parent = new List<int> { 0 };
            Func<int, int> root = a =>
            {
                while (parent[a] != a) a = parent[a] = parent[parent[a]];
                return a;
            };
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (!on[i]) continue;
                    int l = x > 0 ? label[i - 1] : 0;
                    for (int d = -1; d <= 1 && y > 0; d++)
                    {
                        if (x + d < 0 || x + d >= w) continue;
                        int u = label[i - w + d];
                        if (u == 0 || u == l) continue;
                        if (l == 0) l = u;
                        else
                        {
                            int a = root(l), b = root(u);
                            if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b);
                        }
                    }
                    if (l == 0) { l = parent.Count; parent.Add(l); }
                    label[i] = l;
                }
            var blobs = new List<Blob>();
            var index = new int[parent.Count];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (label[i] == 0) continue;
                    int r = root(label[i]);
                    if (index[r] == 0) { blobs.Add(new Blob { X = x, Y = y }); index[r] = blobs.Count; }
                    Blob b = blobs[index[r] - 1];
                    label[i] = index[r];
                    if (x < b.X) { b.W += b.X - x; b.X = x; }
                    b.W = Math.Max(b.W, x - b.X + 1);
                    b.H = y - b.Y + 1;
                    b.Area++;
                }
            return blobs;
        }

        public bool[] Darker(int level)
        {
            var m = new bool[D.Length];
            for (int i = 0; i < m.Length; i++) m[i] = D[i] < level;
            return m;
        }
    }
}
