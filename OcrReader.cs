using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MicroApp
{
    /// <summary>A word as read, with how sure the reader is (0..1).</summary>
    sealed class OcrWord
    {
        public string Text;
        public float Sure;
    }

    /// <summary>
    /// Turns the picture of one line into words. Works with any CTC line model:
    /// PG-OCR (Bangla, Latin) and PP-OCRv6 differ only in height, channels and alphabet.
    /// </summary>
    sealed class OcrLineReader : IDisposable
    {
        readonly InferenceSession _session;
        readonly string _input;
        readonly string[] _alphabet;       // by class number; null = not allowed, class 0 = blank
        readonly int _height, _maxWidth, _channels;
        readonly bool _probabilities;      // the model already ends in a softmax

        public OcrLineReader(string model, string[] alphabet, int height, int maxWidth, int channels, bool probabilities)
        {
            _session = LocalOcr.Open(model);
            _input = _session.InputMetadata.Keys.First();
            _alphabet = alphabet;
            _height = height;
            _maxWidth = maxWidth;
            _channels = channels;
            _probabilities = probabilities;
        }

        public void Dispose() { _session.Dispose(); }

        public List<OcrWord> Read(OcrImage line)
        {
            int w = Math.Max(16, Math.Min(_maxWidth, (int)Math.Round(line.W * (double)_height / line.H)));
            w = (w + 3) / 4 * 4;
            OcrImage g = line.Resize(w, _height, line.H > _height * 1.5);
            int size = w * _height;
            var x = new float[_channels * size];
            for (int i = 0; i < size; i++) x[i] = g.D[i] / 127.5f - 1;
            for (int c = 1; c < _channels; c++) Array.Copy(x, 0, x, c * size, size);

            var input = new DenseTensor<float>(x, new[] { 1, _channels, _height, w });
            using (var result = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_input, input) }))
            {
                Tensor<float> t = result.First().AsTensor<float>();
                var dense = t as DenseTensor<float> ?? t.ToDenseTensor();
                return Decode(dense.Buffer.Span, t.Dimensions[1], t.Dimensions[2]);
            }
        }

        List<OcrWord> Decode(ReadOnlySpan<float> z, int steps, int classes)
        {
            var chars = new List<string>();
            var sure = new List<float>();
            int previous = 0, known = Math.Min(classes, _alphabet.Length);
            for (int t = 0; t < steps; t++)
            {
                ReadOnlySpan<float> row = z.Slice(t * classes, classes);
                int best = 0;
                for (int c = 1; c < known; c++) if (_alphabet[c] != null && row[c] > row[best]) best = c;
                double sum = 0;
                for (int c = 0; c < known; c++)
                    if (c == 0 || _alphabet[c] != null) sum += _probabilities ? row[c] : Math.Exp(row[c] - row[best]);
                float p = (float)((_probabilities ? row[best] : 1) / Math.Max(sum, 1e-9));
                if (best != 0 && best != previous) { chars.Add(_alphabet[best]); sure.Add(p); }
                else if (best != 0) sure[sure.Count - 1] = Math.Max(sure[sure.Count - 1], p);
                previous = best;
            }

            var words = new List<OcrWord>();
            var word = new StringBuilder();
            float least = 1;
            Action end = () =>
            {
                if (word.Length > 0) words.Add(new OcrWord { Text = word.ToString().Normalize(NormalizationForm.FormC), Sure = least });
                word.Clear();
                least = 1;
            };
            for (int i = 0; i < chars.Count; i++)
                foreach (char ch in chars[i])
                {
                    if (char.IsWhiteSpace(ch)) { end(); continue; }
                    word.Append(ch == '\u09F7' ? '\u0964' : ch);   // some books print this sign as the full stop
                    least = Math.Min(least, sure[i]);
                }
            end();
            return words;
        }

        /// <summary>How sure the reader is of a whole line, long words counting more.</summary>
        public static double Confidence(List<OcrWord> words)
        {
            int n = words.Sum(w => w.Text.Length);
            return n == 0 ? 0 : words.Sum(w => w.Sure * w.Text.Length) / n;
        }
    }
}
