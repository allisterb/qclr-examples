// TfliteBench: the C# half of a C#-vs-Python comparison on QNX, built on QNX's MobileNet v2 TFLite codelab
// (qnx.github.io/codelabs/mobilenet-tflite-qnx). Both halves classify the same raw 640x480 RGB frame with the same
// libtensorflow-lite.so (QNX's tflite-runtime 2.21 package), 4 threads, and time the same steps per frame:
//   pre    resize to 224x224 and scale to 0..1 (bench.py: Pillow resize + numpy; here: Resample.cs)
//   set    copy the input tensor in
//   invoke TfLiteInterpreterInvoke
//   post   copy the 1001 scores out and take the best
// and print one RESULT line of JSON with p50/p90/p99/max/mean per step, so tools can compare the two.
//
// Usage: TfliteBench --model PATH --labels PATH --frame PATH [--width 640] [--height 480] [--frames 300]
//                    [--warmup 5] [--threads 4] [--xnnpack 1|0] [--rt-priority N] [--deadline-ms 66.667]
//                    [--alloc 0|1]
// (--alloc 1: a new frame copy and input array every frame, as Python's loop. --rt-priority: sched_setscheduler(0, SCHED_FIFO, N) before loading, as bench.py does, so TFLite's worker threads
// inherit it; misses counts frames slower than --deadline-ms, 15 fps by default.)
// (--xnnpack 1, the default, adds the XNNPACK delegate as tflite_runtime's Python Interpreter does on its own.)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace QClrExamples.Vision
{
    internal static class Program
    {
        #region Methods
        private static int Main(string[] args)
        {
            long t0 = Stopwatch.GetTimestamp();
            var a = Args(args);
            string Get(string k, string d) => a.TryGetValue(k, out var v) ? v : d;
            int width = int.Parse(Get("width", "640")), height = int.Parse(Get("height", "480"));
            int frames = int.Parse(Get("frames", "300")), warmup = int.Parse(Get("warmup", "5")), threads = int.Parse(Get("threads", "4"));
            int rtPriority = int.Parse(Get("rt-priority", "0"));
            double deadlineMs = double.Parse(Get("deadline-ms", (1000.0 / 15).ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            var alloc = Get("alloc", "0") != "0"; // allocate per frame as the Python loop does (tests allocation's effect)
            if (rtPriority > 0)
            {
                Sched.SetFifo(rtPriority);
            }
            var labels = File.ReadAllLines(a["labels"]);
            var frame = File.ReadAllBytes(a["frame"]);
            if (frame.Length != width * height * 3)
            {
                Console.Error.WriteLine($"frame is {frame.Length} bytes, not {width}x{height}x3");
                return 2;
            }

            long tLoad = Stopwatch.GetTimestamp();
            using var interp = new Interpreter(a["model"], threads, Get("xnnpack", "1") != "0");
            double loadMs = Ms(tLoad, Stopwatch.GetTimestamp());
            int inH = interp.InputShape[1], inW = interp.InputShape[2], classes = interp.OutputShape[1];
            var input = new float[inH * inW * 3];
            var scores = new float[classes];
            var resample = new Resample(width, height, inW, inH);

            var times = new long[4][];
            for (var s = 0; s < 4; s++)
            {
                times[s] = new long[frames];
            }
            int best = 0;
            double firstMs = 0;
            int gen0 = 0;
            for (var f = -warmup; f < frames; f++)
            {
                if (f == 0)
                {
                    gen0 = GC.CollectionCount(0);
                }
                long a0 = Stopwatch.GetTimestamp();
                if (alloc)
                {
                    // as bench.py's default: a copy of the frame (frombytes) and a new float input array each frame
                    var copy = (byte[])frame.Clone();
                    input = new float[inH * inW * 3];
                    resample.Run(copy, input, 1f / 255f);
                }
                else
                {
                    resample.Run(frame, input, 1f / 255f);
                }
                long a1 = Stopwatch.GetTimestamp();
                interp.SetInput(input);
                long a2 = Stopwatch.GetTimestamp();
                interp.Invoke();
                long a3 = Stopwatch.GetTimestamp();
                interp.GetOutput(scores);
                best = ArgMax(scores);
                long a4 = Stopwatch.GetTimestamp();
                if (f == -warmup)
                {
                    firstMs = Ms(t0, a4);
                }
                if (f < 0)
                {
                    continue;
                }
                times[0][f] = a1 - a0; times[1][f] = a2 - a1; times[2][f] = a3 - a2; times[3][f] = a4 - a3;
            }
            int collections = GC.CollectionCount(0) - gen0;

            var total = new long[frames];
            for (var f = 0; f < frames; f++)
            {
                total[f] = times[0][f] + times[1][f] + times[2][f] + times[3][f];
            }
            var json = new StringBuilder("{\"lang\":\"csharp\"");
            Field(json, "runtime", "mono " + Environment.Version);
            Field(json, "simd", System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated ? "vector128" : "none");
            Field(json, "frames", frames); Field(json, "threads", threads);
            Field(json, "label", labels[best]); Field(json, "score", scores[best]);
            Field(json, "load_ms", loadMs); Field(json, "first_result_ms", firstMs);
            Field(json, "gc_gen0", collections);
            Field(json, "alloc", alloc ? "per-frame" : "none");
            Field(json, "policy", Sched.Policy()); Field(json, "priority", Sched.Priority());
            var misses = 0;
            foreach (var t in total)
            {
                if (t * 1000.0 / Stopwatch.Frequency > deadlineMs)
                {
                    misses++;
                }
            }
            Field(json, "misses", misses); Field(json, "deadline_ms", deadlineMs);
            foreach (var (name, t) in new[] { ("pre", times[0]), ("set", times[1]), ("invoke", times[2]), ("post", times[3]), ("total", total) })
            {
                json.Append(",\"").Append(name).Append("\":").Append(Stats(t));
            }
            Console.WriteLine($"top: {labels[best]} {scores[best]:F3}");
            Console.WriteLine("RESULT " + json.Append('}'));
            return 0;
        }

        private static int ArgMax(float[] v)
        {
            var best = 0;
            for (var i = 1; i < v.Length; i++)
            {
                if (v[i] > v[best])
                {
                    best = i;
                }
            }
            return best;
        }

        /// <summary>p50/p90/p99/max/mean in ms and the population standard deviation in µs; percentiles are the sorted
        /// value at floor(n*p/100), as bench.py.</summary>
        private static string Stats(long[] ticks)
        {
            var ms = ticks.Select(t => t * 1000.0 / Stopwatch.Frequency).OrderBy(v => v).ToArray();
            double P(int p) => ms[Math.Min(ms.Length - 1, ms.Length * p / 100)];
            var mean = ms.Average();
            var stdUs = Math.Sqrt(ms.Sum(v => (v - mean) * (v - mean)) / ms.Length) * 1000; // population, as bench.py
            return string.Format(CultureInfo.InvariantCulture,
                                 "{{\"p50\":{0:F3},\"p90\":{1:F3},\"p99\":{2:F3},\"max\":{3:F3},\"mean\":{4:F3},\"std_us\":{5:F2}}}",
                                 P(50), P(90), P(99), ms[^1], mean, stdUs);
        }

        private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

        private static void Field(StringBuilder sb, string name, object value) =>
            sb.Append(",\"").Append(name).Append("\":").Append(value switch
            {
                string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
                double d => d.ToString("F3", CultureInfo.InvariantCulture),
                float f => f.ToString("F4", CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture),
            });

        /// <summary>--name value pairs; a name without a value is an error.</summary>
        private static Dictionary<string, string> Args(string[] args)
        {
            if (args.Length % 2 != 0)
            {
                throw new ArgumentException($"{args[^1]} has no value");
            }
            var d = new Dictionary<string, string>();
            for (var i = 0; i < args.Length; i += 2)
            {
                d[args[i].TrimStart('-')] = args[i + 1];
            }
            return d;
        }
        #endregion
    }
}
