using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace MicroApp
{
    /// <summary>
    /// Text recognition, fully offline. Bangla and English are read by MicroApp's own
    /// engine (<see cref="LocalOcr"/>); every other language, and PCs where its models are
    /// missing, by the engine built into Windows 10/11 (Windows.Media.Ocr) with whatever
    /// language packs the machine has installed.
    /// </summary>
    public static class OcrService
    {
        /// <summary>Small captures recognise far better when scaled up first.</summary>
        private const int MinimumWidthForAccuracy = 1000;
        private const int MaximumScale = 4;

        // values of the OcrLanguage setting; anything else is a Windows language tag
        public const string Automatic = "";
        public const string English = "microapp-en";
        public const string Bangla = "microapp-bn";
        public const string WindowsProfile = "windows";

        public static bool IsAvailable
        {
            get
            {
                if (LocalOcr.IsAvailable) return true;
                try { return OcrEngine.AvailableRecognizerLanguages.Count > 0; }
                catch (Exception) { return false; }
            }
        }

        /// <summary>Installed recognizer languages, as (tag, display name) pairs.</summary>
        public static IList<KeyValuePair<string, string>> AvailableLanguages()
        {
            var list = new List<KeyValuePair<string, string>>();
            try
            {
                foreach (var lang in OcrEngine.AvailableRecognizerLanguages)
                {
                    list.Add(new KeyValuePair<string, string>(lang.LanguageTag, lang.DisplayName));
                }
            }
            catch (Exception)
            {
                // no OCR packs installed -- caller shows the empty state
            }
            return list;
        }

        /// <summary>
        /// Recognises the bitmap and returns plain text. <paramref name="keepLines"/>
        /// keeps the layout's line breaks; otherwise everything is flowed into one
        /// paragraph (better when pulling a sentence out of a wrapped column).
        /// </summary>
        public static string Recognize(Bitmap source, string languageTag, bool keepLines)
        {
            if (source == null) return string.Empty;

            OcrScript script;
            if (UseOwnEngine(languageTag, out script))
            {
                try
                {
                    List<string> lines = LocalOcr.Read(Grey(source), script).Split('\n').ToList();
                    return Compose(keepLines ? lines : lines.Where(l => l.Length > 0).Select(l => l.Replace('\t', ' ')).ToList(), keepLines);
                }
                catch (Exception) when (script != OcrScript.Bangla && AvailableLanguages().Count > 0)
                {
                    // the engine cannot run here (Visual C++ runtime missing, out of memory): let Windows read it
                }
            }

            // WinRT calls are async; this runs off the UI thread so the wait can't deadlock
            return Task.Run(() => RecognizeAsync(source, languageTag, keepLines)).GetAwaiter().GetResult();
        }

        private static bool UseOwnEngine(string languageTag, out OcrScript script)
        {
            script = languageTag == English ? OcrScript.English : languageTag == Bangla ? OcrScript.Bangla : OcrScript.Auto;
            if (!LocalOcr.IsAvailable) return false;
            if (script != OcrScript.Auto) return true;
            return string.IsNullOrEmpty(languageTag) && !WindowsReadsAnotherScript();
        }

        /// <summary>
        /// True on, say, an Arabic or Japanese Windows with its OCR pack: there "Automatic"
        /// stays with Windows, because MicroApp's engine knows Bangla and Latin letters only.
        /// </summary>
        private static bool WindowsReadsAnotherScript()
        {
            try
            {
                OcrEngine engine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (engine == null) return false;
                string script = engine.RecognizerLanguage.Script;
                return script != "Latn" && script != "Beng";
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static OcrImage Grey(Bitmap source)
        {
            var o = new OcrImage(source.Width, source.Height);
            BitmapData data = source.LockBits(new Rectangle(0, 0, o.W, o.H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[o.W * 4];
                for (int y = 0; y < o.H; y++)
                {
                    Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, row.Length);
                    for (int x = 0; x < o.W; x++)
                        o.D[y * o.W + x] = (byte)((row[x * 4] * 114 + row[x * 4 + 1] * 587 + row[x * 4 + 2] * 299 + 500) / 1000);
                }
            }
            finally
            {
                source.UnlockBits(data);
            }
            return o;
        }

        private static async Task<string> RecognizeAsync(Bitmap source, string languageTag, bool keepLines)
        {
            var engine = CreateEngine(languageTag);
            if (engine == null)
            {
                throw new InvalidOperationException(
                    "Windows has no OCR language pack installed. Add one under " +
                    "Settings > Time & language > Language & region.");
            }

            using (var scaled = ScaleForAccuracy(source))
            using (var stream = new MemoryStream())
            {
                scaled.Save(stream, ImageFormat.Bmp);
                stream.Position = 0;

                using (var winStream = new InMemoryRandomAccessStream())
                {
                    await winStream.WriteAsync(stream.ToArray().AsBuffer());
                    winStream.Seek(0);

                    var decoder = await BitmapDecoder.CreateAsync(winStream);
                    using (var software = await decoder.GetSoftwareBitmapAsync(
                               BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied))
                    {
                        var result = await engine.RecognizeAsync(software);
                        return Compose(result, keepLines);
                    }
                }
            }
        }

        private static OcrEngine CreateEngine(string languageTag)
        {
            if (languageTag == Bangla) languageTag = "bn";
            else if (languageTag == English) languageTag = "en-US";
            if (!string.IsNullOrEmpty(languageTag) && languageTag != WindowsProfile)
            {
                try
                {
                    var engine = OcrEngine.TryCreateFromLanguage(new Language(languageTag));
                    if (engine != null) return engine;
                }
                catch (ArgumentException)
                {
                    // bad tag saved in settings -- fall through to the profile default
                }
            }
            return OcrEngine.TryCreateFromUserProfileLanguages()
                   ?? (OcrEngine.AvailableRecognizerLanguages.Count > 0
                           ? OcrEngine.TryCreateFromLanguage(OcrEngine.AvailableRecognizerLanguages[0])
                           : null);
        }

        private static Bitmap ScaleForAccuracy(Bitmap source)
        {
            int scale = 1;
            while (source.Width * (scale + 1) <= MinimumWidthForAccuracy && scale < MaximumScale)
            {
                scale++;
            }
            if (scale == 1)
            {
                return new Bitmap(source);
            }

            var scaled = new Bitmap(source.Width * scale, source.Height * scale, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.DrawImage(source, new Rectangle(0, 0, scaled.Width, scaled.Height));
            }
            return scaled;
        }

        private static string Compose(OcrResult result, bool keepLines)
        {
            if (result == null || result.Lines == null) return string.Empty;

            var lines = result.Lines
                .Select(line => string.Join(" ", line.Words.Select(w => w.Text)))
                .Where(text => text.Length > 0)
                .ToList();
            return Compose(lines, keepLines);
        }

        private static string Compose(List<string> lines, bool keepLines)
        {
            if (lines.Count == 0) return string.Empty;
            if (keepLines) return string.Join("\r\n", lines);

            // one paragraph: join lines with a space, but respect hyphenated wraps
            var flat = new StringBuilder();
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i];
                if (i > 0)
                {
                    if (flat.Length > 0 && flat[flat.Length - 1] == '-')
                    {
                        flat.Length -= 1;
                    }
                    else
                    {
                        flat.Append(' ');
                    }
                }
                flat.Append(line);
            }
            return flat.ToString();
        }
    }
}
