#nullable enable
using System;

namespace QClrExamples.Vision
{
    /// <summary>The classifier's pure steps: label names, MobileNet v2's input normalization, and the top-1 result.</summary>
    public static class Classify
    {
        #region Methods

        /// <summary>
        /// A label line's first name: "n03063599 coffee mug" gives "coffee mug", "n01440764 tench, Tinca tinca" gives
        /// "tench". The WordNet id ("n" and 8 digits, then a space) is dropped only when present.
        /// </summary>
        public static string Name(string line)
        {
            bool id = line.Length > 10 && line[0] == 'n' && line[9] == ' ' && IsDigits(line.AsSpan(1, 8));
            string names = id ? line.Substring(10) : line;
            int comma = names.IndexOf(',');
            return (comma >= 0 ? names.Substring(0, comma) : names).Trim();
        }

        /// <summary>
        /// HWC RGB bytes (Side × Side × 3) to NCHW floats, with ImageNet's mean and standard deviation. False, writing
        /// nothing, if a length is wrong.
        /// </summary>
        public static bool Normalize(ReadOnlySpan<byte> hwc, Span<float> nchw)
        {
            if (hwc.Length != FrameRing.TensorBytes || nchw.Length != FrameRing.TensorBytes)
            {
                return false;
            }

            for (int c = 0; c < 3; c++)
            {
                float scale = 1f / (255f * Std[c]), offset = Mean[c] / Std[c];
                for (int p = 0; p < Plane; p++)
                {
                    nchw[c * Plane + p] = hwc[p * 3 + c] * scale - offset;
                }
            }

            return true;
        }

        /// <summary>
        /// The highest logit's index and its softmax probability in permille (0-1000). False when there are no logits,
        /// more than <see cref="FrameRing.Classes"/>, or a non-finite one.
        /// </summary>
        public static bool TopOne(ReadOnlySpan<float> logits, out int best, out int permille)
        {
            best = 0;
            permille = 0;
            if (logits.Length == 0 || logits.Length > FrameRing.Classes)
            {
                return false;
            }

            foreach (float logit in logits)
            {
                if (!float.IsFinite(logit))
                {
                    return false;
                }
            }

            for (int i = 1; i < logits.Length; i++)
            {
                best = logits[i] > logits[best] ? i : best;
            }

            // the best term is exp(0) = 1, so the sum is at least 1 and the score at most 1
            double sum = 0;
            foreach (float logit in logits)
            {
                sum += Math.Exp(logit - logits[best]);
            }

            permille = (int)Math.Round(1000 / sum);
            return true;
        }

        private static bool IsDigits(ReadOnlySpan<char> text)
        {
            foreach (char c in text)
            {
                if (c < '0' || c > '9')
                {
                    return false;
                }
            }

            return true;
        }

        #endregion

        #region Fields

        private const int Plane = FrameRing.Side * FrameRing.Side;

        private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f }, Std = { 0.229f, 0.224f, 0.225f };

        #endregion
    }
}
