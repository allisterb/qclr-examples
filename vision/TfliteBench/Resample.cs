using System;
using System.Runtime.Intrinsics;

namespace QClrExamples.Vision
{
    /// <summary>
    /// Bicubic downscale of packed RGB bytes to a normalized float tensor, with the weights of Pillow's
    /// Image.resize(), whose default filter for RGB images is BICUBIC (the codelab calls resize with no filter). Per
    /// output pixel, Pillow's cubic kernel (a = -0.5) spans a support of 2, widened by the scale factor when shrinking,
    /// and the weights are normalized to sum 1. The filter is separable and linear, so the passes can go in either order:
    /// here the vertical pass comes first, because each of its output rows is a weighted sum of whole input rows
    /// (contiguous, so 4-float vectors), and the horizontal pass then runs on the short rows, one 4-lane multiply-add per
    /// tap (R, G, B and a lane that is ignored). Pillow works in 8-bit fixed point and clips to 0..255 after each pass;
    /// this works in float and clips once at the end, so the two inputs match in weights, not to the last bit.
    /// Coefficients and buffers are made once; Run allocates nothing.
    /// </summary>
    internal sealed class Resample
    {
        #region Constructors
        public Resample(int inWidth, int inHeight, int outWidth, int outHeight)
        {
            if (inWidth * 3 % 16 != 0)
            {
                throw new ArgumentException("input rows must be a multiple of 16 bytes");
            }
            (this.inWidth, this.inHeight, this.outWidth, this.outHeight) = (inWidth, inHeight, outWidth, outHeight);
            (hStart, hWeights, hTaps) = Coefficients(inWidth, outWidth);
            (vStart, vWeights, vTaps) = Coefficients(inHeight, outHeight);
            frame = new float[inWidth * inHeight * 3];
            // + 4: the horizontal pass reads one float past a row's last pixel (the ignored fourth lane)
            columns = new float[outHeight * inWidth * 3 + 4];
        }
        #endregion

        #region Methods
        /// <summary>Resizes rgb (inWidth x inHeight x 3 bytes) into dst (outHeight x outWidth x 3 floats), times scale,
        /// clipped to 0..255 * scale as Pillow clips to bytes.</summary>
        // SAFETY: unsafe only for the fixed block below, whose bounds are argued there.
        public unsafe void Run(byte[] rgb, float[] dst, float scale)
        {
            if (rgb.Length < inWidth * inHeight * 3 || dst.Length < outWidth * outHeight * 3)
            {
                throw new ArgumentException("buffer too small");
            }
            int row = inWidth * 3, n = inWidth * inHeight * 3;
            var top = Vector128.Create(255f * scale);
            // SAFETY: every pointer stays inside its array: n and row are multiples of 16 (checked in the constructor);
            // vStart[y] + vTaps <= inHeight and hStart[x] + hTaps <= inWidth (Coefficients); the horizontal pass's
            // 4-float loads end at most one float past a row, which the + 4 of columns covers; lengths checked above.
            fixed (byte* src = rgb)
            fixed (float* f = frame, cols = columns, vw0 = vWeights, hw0 = hWeights, d0 = dst)
            fixed (int* vs = vStart, hs = hStart)
            {
                for (var i = 0; i < n; i += 16)
                {
                    var (lo, hi) = Vector128.Widen(Vector128.Load(src + i));
                    var (a, b) = Vector128.Widen(lo);
                    var (c, d) = Vector128.Widen(hi);
                    Vector128.ConvertToSingle(a).Store(f + i);
                    Vector128.ConvertToSingle(b).Store(f + i + 4);
                    Vector128.ConvertToSingle(c).Store(f + i + 8);
                    Vector128.ConvertToSingle(d).Store(f + i + 12);
                }
                float* vw = vw0;
                for (var y = 0; y < outHeight; y++, vw += vTaps)
                {
                    float* o = cols + y * row;
                    float* s = f + vs[y] * row;
                    var w0 = Vector128.Create(vw[0] * scale);
                    for (var i = 0; i < row; i += 4)
                    {
                        (Vector128.Load(s + i) * w0).Store(o + i);
                    }
                    for (var k = 1; k < vTaps; k++)
                    {
                        s += row;
                        var w = Vector128.Create(vw[k] * scale);
                        for (var i = 0; i < row; i += 4)
                        {
                            (Vector128.Load(o + i) + Vector128.Load(s + i) * w).Store(o + i);
                        }
                    }
                }
                for (var y = 0; y < outHeight; y++)
                {
                    float* r = cols + y * row;
                    float* d = d0 + y * outWidth * 3;
                    float* hw = hw0;
                    for (var x = 0; x < outWidth; x++, d += 3, hw += hTaps)
                    {
                        float* p = r + hs[x] * 3;
                        var acc = Vector128<float>.Zero;
                        for (var k = 0; k < hTaps; k++, p += 3)
                        {
                            acc += Vector128.Load(p) * Vector128.Create(hw[k]);
                        }
                        acc = Vector128.Min(Vector128.Max(acc, Vector128<float>.Zero), top);
                        d[0] = acc.GetElement(0);
                        d[1] = acc.GetElement(1);
                        d[2] = acc.GetElement(2);
                    }
                }
            }
        }

        /// <summary>Pillow's cubic kernel (a = -0.5), support 2.</summary>
        private static double Cubic(double x)
        {
            const double a = -0.5;
            x = Math.Abs(x);
            return x < 1 ? ((a + 2) * x - (a + 3)) * x * x + 1
                 : x < 2 ? (((x - 5) * x + 8) * x - 4) * a
                 : 0;
        }

        /// <summary>Pillow's precompute_coeffs for the bicubic filter (support 2, widened by the downscale factor),
        /// flattened: taps weights per output pixel, starting at start[o]; windows near the edge are shifted inward and
        /// zero-padded so every one has the same width.</summary>
        private static (int[] Start, float[] Weights, int Taps) Coefficients(int inSize, int outSize)
        {
            var scale = (double)inSize / outSize;
            var filterScale = Math.Max(scale, 1.0);
            var support = 2.0 * filterScale;
            var taps = Math.Min((int)Math.Ceiling(support) * 2 + 1, inSize);
            var start = new int[outSize];
            var weights = new float[outSize * taps];
            for (var o = 0; o < outSize; o++)
            {
                var center = (o + 0.5) * scale;
                var min = Math.Max((int)(center - support + 0.5), 0);
                var max = Math.Min((int)(center + support + 0.5), inSize);
                var first = Math.Min(min, inSize - taps); // window [first, first + taps) covers [min, max)
                var w = new double[max - min];
                double sum = 0;
                for (var k = 0; k < w.Length; k++)
                {
                    w[k] = Cubic((k + min - center + 0.5) / filterScale);
                    sum += w[k];
                }
                start[o] = first;
                for (var k = 0; k < w.Length; k++)
                {
                    weights[o * taps + (min - first) + k] = (float)(sum == 0 ? 0 : w[k] / sum);
                }
            }
            return (start, weights, taps);
        }
        #endregion

        #region Fields
        private readonly int inWidth, inHeight, outWidth, outHeight, hTaps, vTaps;
        private readonly int[] hStart, vStart;
        private readonly float[] hWeights, vWeights, frame, columns;
        #endregion
    }
}
