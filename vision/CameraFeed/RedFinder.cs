using System;

namespace QClrExamples.Vision
{
    /// <summary>Finds the red area in a YUY2 frame by colour alone (no model), for CameraFeed's tracking.</summary>
    public static class RedFinder
    {
        #region Methods

        /// <summary>
        /// The centre of the red pixels in a YUY2 frame (<paramref name="width"/> × <paramref name="height"/>, width even),
        /// in frame pixels. Every other row is sampled, each pixel pair (one Cb, one Cr) once. A pair is red when
        /// v = Cr - 128 is at least <paramref name="threshold"/>, and with u = Cb - 128, u &gt; -v (not orange or yellow) and
        /// 2u &lt; v (not magenta or pink). False when fewer than <paramref name="minSamples"/> pairs are red, or a size is
        /// wrong; <paramref name="samples"/> is the red pairs' count either way (0 for a wrong size).
        /// </summary>
        public static bool Find(ReadOnlySpan<byte> yuy2, int width, int height, int threshold, int minSamples,
            out int x, out int y, out int samples)
        {
            x = y = samples = 0;
            if (width < 2 || height < 1 || (width & 1) != 0 || yuy2.Length < (long)width * height * 2)
            {
                return false;
            }

            long sumX = 0, sumY = 0;
            int count = 0, pairs = width / 2;
            for (int row = 0; row < height; row += 2)
            {
                var line = yuy2.Slice(row * width * 2, width * 2);
                for (int pair = 0; pair < pairs; pair++)
                {
                    int u = line[pair * 4 + 1] - 128, v = line[pair * 4 + 3] - 128;
                    if (v >= threshold && u > -v && 2 * u < v)
                    {
                        sumX += pair * 2 + 1;
                        sumY += row;
                        count++;
                    }
                }
            }

            samples = count;
            if (count == 0 || count < minSamples)
            {
                return false;
            }

            x = (int)(sumX / count);
            y = (int)(sumY / count);
            return true;
        }

        #endregion
    }
}
