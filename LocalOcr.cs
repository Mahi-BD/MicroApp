using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;

namespace MicroApp
{
    enum OcrScript
    {
        Auto,
        English,
        Bangla
    }

    /// <summary>
    /// MicroApp's own text recognition for Bangla and English (and other Latin-script
    /// languages). Runs on this PC only. The models sit in Models\ocr next to the exe:
    /// PG-OCR by loay (line finder, Bangla, Latin) and PaddleOCR's PP-OCRv6, all Apache-2.0.
    /// </summary>
    static class LocalOcr
    {
        const string FinderFile = "lines.onnx", BanglaFile = "bangla.onnx", LatinFile = "latin.onnx", ScreenFile = "ppocrv6.onnx";

        /// <summary>Lines are enlarged to about this height; screen text is only 10-16 pixels tall.</summary>
        const double TargetHeight = 72;

        /// <summary>The loaded models take a few hundred MB, so they are let go when not used for a while.</summary>
        static readonly TimeSpan KeepLoaded = TimeSpan.FromMinutes(3);

        public static string Folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Models", "ocr");

        static readonly object _lock = new object();
        static OcrLineFinder _finder;
        static OcrLineReader _bangla, _latin, _screen;
        static Timer _release;

        public static bool IsAvailable
        {
            get
            {
                // onnxruntime.dll ships as 64-bit only
                return Environment.Is64BitProcess &&
                       new[] { FinderFile, BanglaFile, LatinFile, ScreenFile }.All(f => File.Exists(Path.Combine(Folder, f)));
            }
        }

        internal static InferenceSession Open(string file)
        {
            using (var o = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                EnableCpuMemArena = false,
                IntraOpNumThreads = Math.Max(1, Math.Min(Path.GetFileName(file) == FinderFile ? 8 : 4, Environment.ProcessorCount / 2)),
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
            })
            {
                return new InferenceSession(file, o);
            }
        }

        /// <summary>Alphabets are embedded: "class number, tab, character" per line.</summary>
        static string[] Alphabet(string name)
        {
            using (Stream s = typeof(LocalOcr).Assembly.GetManifestResourceStream("MicroApp.ocr-" + name + ".txt"))
            using (var r = new StreamReader(s, Encoding.UTF8))
            {
                var map = new Dictionary<int, string>();
                for (string line; (line = r.ReadLine()) != null;)
                {
                    int tab = line.IndexOf('\t');
                    if (tab > 0) map[int.Parse(line.Substring(0, tab))] = line.Substring(tab + 1);
                }
                var o = new string[map.Keys.Max() + 1];
                foreach (var kv in map) o[kv.Key] = kv.Value;
                return o;
            }
        }

        /// <summary>Reads a picture; lines are separated by \n, far-apart cells by a tab.</summary>
        public static string Read(OcrImage picture, OcrScript script)
        {
            lock (_lock)
            {
                if (_release == null) _release = new Timer(s => Release());
                _release.Change(Timeout.Infinite, Timeout.Infinite);
                try
                {
                    if (_finder == null) _finder = new OcrLineFinder(Path.Combine(Folder, FinderFile));
                    if (script != OcrScript.English && _bangla == null)
                        _bangla = new OcrLineReader(Path.Combine(Folder, BanglaFile), Alphabet("bangla"), 80, 2048, 1, false);
                    if (script != OcrScript.Bangla && _latin == null)
                    {
                        _latin = new OcrLineReader(Path.Combine(Folder, LatinFile), Alphabet("latin"), 80, 2048, 1, false);
                        _screen = new OcrLineReader(Path.Combine(Folder, ScreenFile), Alphabet("ppocrv6"), 48, 3200, 3, true);
                    }
                    return ReadPage(picture, script);
                }
                finally
                {
                    _release.Change(KeepLoaded, Timeout.InfiniteTimeSpan);
                }
            }
        }

        static void Release()
        {
            // a capture is running: it sets the timer again when it is done
            if (!Monitor.TryEnter(_lock)) return;
            try
            {
                foreach (IDisposable d in new IDisposable[] { _finder, _bangla, _latin, _screen }) if (d != null) d.Dispose();
                _finder = null;
                _bangla = _latin = _screen = null;
            }
            finally
            {
                Monitor.Exit(_lock);
            }
        }

        // ---------------------------------------------------------------- lines -> words

        /// <summary>Two readers with different strengths (prose, code); the surer one wins.</summary>
        static List<OcrWord> ReadLatin(OcrImage line)
        {
            List<OcrWord> a = _latin.Read(line), b = _screen.Read(line);
            return OcrLineReader.Confidence(b) > OcrLineReader.Confidence(a) ? b : a;
        }

        static List<OcrWord> ReadLine(OcrImage line, OcrScript script)
        {
            if (script == OcrScript.English) return ReadLatin(line);
            List<OcrWord> bangla = _bangla.Read(line);
            if (script == OcrScript.Bangla) return bangla;

            // the Bangla reader copes with English words inside a Bangla line, so only
            // lines without real Bangla go to the English readers
            int all = bangla.Sum(w => w.Text.Length);
            int own = bangla.Where(w => w.Sure > 0.3f).Sum(w => w.Text.Count(c => c >= '\u0980' && c <= '\u09FF'));
            if (own >= 2 && own >= 0.12 * all) return bangla;
            List<OcrWord> latin = ReadLatin(line);
            return latin.Count > 0 && OcrLineReader.Confidence(latin) >= OcrLineReader.Confidence(bangla) - 0.1 ? latin : bangla;
        }

        static List<OcrWord>[] ReadLines(IList<OcrImage> lines, OcrScript script)
        {
            var o = new List<OcrWord>[lines.Count];
            Parallel.For(0, lines.Count, new ParallelOptions { MaxDegreeOfParallelism = 2 },
                i => o[i] = ReadLine(lines[i], script));
            return o;
        }

        static OcrImage Crop(OcrImage g, OcrBox b)
        {
            int y = (int)Math.Round(b.Y0), x = (int)Math.Round(b.Left);
            return g.Crop(x, y, Math.Max(x + 4, (int)Math.Round(b.Right)), Math.Max(y + 4, (int)Math.Round(b.Y1)));
        }

        static double Confidence(OcrImage g, IEnumerable<OcrBox> boxes, OcrScript script)
        {
            var words = ReadLines(boxes.OrderByDescending(b => b.W).Take(2).Select(b => Upright(Crop(g, b))).ToList(), script).SelectMany(w => w).ToList();
            return OcrLineReader.Confidence(words);
        }

        /// <summary>Light text on a dark ground is turned into dark on light.</summary>
        static OcrImage Upright(OcrImage line) { return line.Percentile(50) < 110 ? line.Invert() : line; }

        // ---------------------------------------------------------------- the page

        /// <summary>Median line height, long lines counting more than scraps.</summary>
        static double TypicalHeight(List<OcrBox> boxes)
        {
            double half = boxes.Sum(b => b.W) / 2;
            foreach (OcrBox b in boxes.OrderBy(b => b.H)) if ((half -= b.W) <= 0) return b.H;
            return boxes[0].H;
        }

        static OcrImage Enlarge(OcrImage g, out int side)
        {
            side = 0;
            int m = Math.Max(g.W, g.H);
            double z = m < 1000 ? Math.Min(2.0, 1600.0 / m) : 1;   // more would break blurred lines into pieces
            OcrImage flat = g.Flatten(), look = z > 1 ? flat.Resize((int)Math.Round(g.W * z), (int)Math.Round(g.H * z), false) : flat;
            List<OcrBox> boxes = _finder.Find(look, Math.Min(Math.Max(look.W, look.H), 1920));
            if (boxes.Count == 0) return g;
            double k = Math.Min(TargetHeight / (TypicalHeight(boxes) / z), Math.Min(5.0, 4000.0 / m));
            if (k < 1.25) return g;
            // small text needs a close look to box it exactly; larger text is found faster, and
            // when blurred also better, from further away
            side = k < 2 ? 1280 : 1920;
            return g.Resize((int)Math.Round(g.W * k), (int)Math.Round(g.H * k), false);
        }

        static List<OcrBox> Find(OcrImage g, int side)
        {
            return _finder.Find(g.Flatten(), side == 0 ? 0 : Math.Min(side, Math.Max(g.W, g.H)));
        }

        static OcrImage Straighten(OcrImage g, int side, OcrScript script, out List<OcrBox> boxes)
        {
            bool sideways, again;
            double t = _finder.Tilt(g.Flatten(), out sideways);
            if (sideways)
            {
                g = g.TurnClockwise();
                t = _finder.Tilt(g.Flatten(), out again);
            }
            for (int i = 0; i < 2 && Math.Abs(t) > 0.25; i++)
            {
                g = g.Rotate(t);
                if (Math.Abs(t) < 1.5) break;      // small angles are measured well the first time
                t = _finder.Tilt(g.Flatten(), out again);
            }
            boxes = Find(g, side);
            if (boxes.Count == 0) return g;

            double up = Confidence(g, boxes, script);
            if (up < 0.8)
            {
                // perhaps upside down: read the longest lines both ways and keep the better one
                OcrImage f = g.Turn180();
                List<OcrBox> other = Find(f, side);
                if (other.Count > 0 && Confidence(f, other, script) > up + 0.1)
                {
                    boxes = other;
                    return f;
                }
            }
            return g;
        }

        static readonly Regex Number = new Regex(@"^[(\[-]*[\u09E6-\u09EF0-9]{1,4}[)\].\u0964-]*$");

        /// <summary>
        /// Page numbers and list numbers the line finder passes over: small groups of ink
        /// outside every line, kept only when they read as a number without doubt.
        /// </summary>
        static List<OcrBox> LoneNumbers(OcrImage g, List<OcrBox> boxes, OcrScript script)
        {
            var o = new List<OcrBox>();
            if (boxes.Count < 4) return o;
            double med = OcrLineFinder.Median(boxes.Select(b => b.H));
            bool[] ink = g.Flatten().Darker(128);
            foreach (OcrBox b in boxes)
                for (int y = Math.Max(0, (int)(b.Y0 - 0.15 * med)); y < Math.Min(g.H, (int)(b.Y1 + 0.15 * med)); y++)
                    for (int x = (int)b.Left; x < Math.Min(g.W, (int)b.Right); x++) ink[y * g.W + x] = false;

            // digits of one number stand close together: bridge small gaps along the rows
            int gap = Math.Max(3, (int)(med * 0.5));
            var joined = (bool[])ink.Clone();
            for (int y = 0; y < g.H; y++)
                for (int x = 0, last = -1; x < g.W; x++)
                {
                    if (!ink[y * g.W + x]) continue;
                    if (last >= 0 && x - last <= gap) for (int i = last + 1; i < x; i++) joined[y * g.W + i] = true;
                    last = x;
                }
            int[] label;
            foreach (OcrImage.Blob c in OcrImage.Blobs(joined, g.W, g.H, out label))
            {
                if (c.H <= 0.25 * med || c.H >= 1.2 * med || c.W <= 0.15 * med || c.W >= 5 * med) continue;
                if (c.X <= 3 || c.Y <= 3 || c.X + c.W >= g.W - 3 || c.Y + c.H >= g.H - 3) continue;
                double p = 0.3 * med;
                var b = new OcrBox { X0 = c.X, X1 = c.X + c.W, Y0 = Math.Max(0, c.Y - p), Y1 = Math.Min(g.H, c.Y + c.H + p), Left = Math.Max(0, c.X - med), Right = Math.Min(g.W, c.X + c.W + med) };
                // a scrap of a letter right above or below a line is not a number of its own
                if (boxes.Any(q => Math.Min(q.X1, b.X1) > Math.Max(q.X0, b.X0) && Math.Max(q.Y0, b.Y0) - Math.Min(q.Y1, b.Y1) < 0.35 * med)) continue;
                o.Add(b);
            }
            if (o.Count == 0 || o.Count > 60) return new List<OcrBox>();
            List<OcrWord>[] read = ReadLines(o.Select(b => Crop(g, b)).ToList(), script);
            return o.Where((b, i) => read[i].Count > 0 && read[i].All(w => w.Sure > 0.7f) && Number.IsMatch(string.Concat(read[i].Select(w => w.Text)))).ToList();
        }

        /// <summary>In the margins of a line, paints out strokes running through its full height: the edge of the paper, a border, a picture.</summary>
        static OcrImage WithoutEdges(OcrImage c, OcrBox b)
        {
            int left = (int)(b.X0 - b.Left), right = (int)(c.W - (b.Right - b.X1));
            int[] label;
            var blobs = OcrImage.Blobs(c.Flatten().Darker(175), c.W, c.H, out label);
            var mask = new OcrImage(c.W, c.H);
            bool any = false;
            for (int k = 0; k < blobs.Count; k++)
            {
                OcrImage.Blob s = blobs[k];
                if (s.Y > 1 || s.Y + s.H < c.H - 1 || (s.X + s.W > left && s.X < right)) continue;
                any = true;
                for (int i = 0; i < label.Length; i++) if (label[i] == k + 1) mask.D[i] = 255;
            }
            if (!any) return c;
            mask = mask.Max(5, 3);
            byte paper = (byte)c.Percentile(80);
            var o = new OcrImage(c.W, c.H, (byte[])c.D.Clone());
            for (int i = 0; i < o.D.Length; i++) if (mask.D[i] != 0) o.D[i] = paper;
            return o;
        }

        static string ReadPage(OcrImage picture, OcrScript script)
        {
            int m = Math.Max(picture.W, picture.H), side;
            if (m > 5000) picture = picture.Resize((int)(picture.W * 5000.0 / m), (int)(picture.H * 5000.0 / m), true);
            OcrImage page = Enlarge(picture, out side);
            List<OcrBox> boxes;
            OcrImage g = Straighten(page, side, script, out boxes);

            if (picture.W > 3 * picture.H && picture.W < 25 * picture.H)
            {
                // a cut-out of one line: reading it whole is often better, above all when it is
                // small or blurred and the line finder only sees pieces of it
                var whole = new List<OcrBox> { new OcrBox { X1 = picture.W, Y1 = picture.H, Right = picture.W } };
                double lead = OcrLineFinder.Order(boxes).Sum(b => b.Count) < 2 ? -0.15 : 0.1;
                if (boxes.Count == 0 || Confidence(picture, whole, script) >= Confidence(g, boxes, script) + lead) { g = picture; boxes = whole; }
            }
            boxes.AddRange(LoneNumbers(g, boxes, script));
            if (boxes.Count == 0) return string.Empty;
            g = g.EraseRules(OcrLineFinder.Median(boxes.Select(b => b.H)));
            OcrLineFinder.Fit(boxes, g.Flatten());

            List<List<List<OcrBox>>> blocks = OcrLineFinder.Order(boxes);
            List<OcrBox> flat = blocks.SelectMany(b => b).SelectMany(r => r).ToList();
            var crops = new OcrImage[flat.Count];
            Parallel.For(0, crops.Length, i => crops[i] = WithoutEdges(Upright(Crop(g, flat[i])), flat[i]));
            List<OcrWord>[] words = ReadLines(crops, script);
            return Compose(blocks, flat.Select((b, i) => new { b, i }).ToDictionary(v => v.b, v => string.Join(" ", words[v.i].Select(w => w.Text))));
        }

        static string Compose(List<List<List<OcrBox>>> blocks, Dictionary<OcrBox, string> read)
        {
            var o = new StringBuilder();
            foreach (var block in blocks)
            {
                var rows = block.Select(r => r.Where(b => read[b].Length > 0).ToList()).Where(r => r.Count > 0).ToList();
                double step = OcrLineFinder.Median(rows.Skip(1).Select((r, i) => r.Min(b => b.Y0) - rows[i].Min(b => b.Y0)));
                if (o.Length > 0 && rows.Count > 0) o.Append("\n\n");
                for (int i = 0; i < rows.Count; i++)
                {
                    // a blank line where the page leaves clearly more room than usual
                    if (i > 0) o.Append(rows[i].Min(b => b.Y0) - rows[i - 1].Min(b => b.Y0) > 1.6 * step ? "\n\n" : "\n");
                    for (int k = 0; k < rows[i].Count; k++)
                    {
                        if (k > 0) o.Append(rows[i][k].X0 - rows[i][k - 1].X1 > 1.2 * rows[i][k - 1].H ? '\t' : ' ');
                        o.Append(read[rows[i][k]]);
                    }
                }
            }
            return o.ToString();
        }
    }
}
