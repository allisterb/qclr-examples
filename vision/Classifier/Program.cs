// The managed half of the hybrid vision example (task 0023), a Tier 2 program on Mono at normal priority. CameraFeed
// (Tier 0) publishes 224x224 RGB frames in the sealed shared memory /qclr-vision and rings this program's doorbell; on
// each ring the worker reads the newest slot (the seqlock's reader side, FrameReader), normalizes it for MobileNet v2,
// runs ONNX Runtime and sends the top-1 class and its softmax score back to CameraFeed as a Result pulse, over the
// connection its Hello went on. CameraFeed validates every pulse, so a bug here costs results, never CameraFeed's
// timing. No doorbell for 3 s, or CameraFeed gone (EBADF, ENXIO or ESRCH on a send), makes it say hello again,
// re-mapping the memory if CameraFeed restarted (the old mapping is unmapped: one thread owns it).
//
//   Classifier [--model path] [--threads n] [--labels file] [--count n] [--gc-stress] [--fuzz] [--exit-after-writer]
//              [--display]
//
//   --model             an .onnx file, or a folder holding exactly one (default /data/qclr-ort/model/mobilenetv2-12);
//                       its input must be 1x3x224x224 floats and its output 1000 scores
//   --threads           ONNX Runtime's intra-op threads (default 4)
//   --labels            class names, one per line in ImageNet's order ("n01440764 tench, Tinca tinca": the first name
//                       is printed); default synset.txt beside the program, if there; without one, class indices
//   --count             stop after n inferences (default: run until stopped)
//   --gc-stress         allocate and drop about 50 MB per inference and collect, to show Tier 2's GC can't reach Tier 0
//   --fuzz              no inference: once connected, send CameraFeed the bad pulses in Fuzzer.cs, then exit
//   --exit-after-writer exit once the memory it was connected to is gone (the test tool passes it)
//   --display           show each result on the Pi's HDMI display (QClr.PiHw.Framebuffer, task 0026): the frame it
//                       classified at 2x, the label, score and timings; drawn after the result is sent, so it only delays the next inference.
//                       Needs a boot without QNX Screen's drm-rpi5; if the display can't be opened, it runs without one
//
// Prints a [T2] line per inference, a counters line every 2 s, and a summary. QNX's ORT build prints many "Schema
// error" lines to stderr at start: they're harmless (ONNX's operator registry is linked twice).
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using QClr.Qnx;
using QClr.PiHw.Framebuffer;
using QClrExamples.Vision;

static class Program
{
    const int ESRCH = 3, ENXIO = 6, EBADF = 9;
    const int Side = FrameRing.Side;

    static long inferences, skips, torn, ortErrors, badOutputs, sendErrors, hellos, rehellos;
    static int lastHelloError;
    // the last result sent, for the display
    static int lastBest = -1, lastPermille, lastInferMs, lastE2eMs;
    static uint lastFrame;
    static double postMsMax;
    static long slowPosts;
    static volatile bool stopped;

    enum Sent
    {
        Sent,
        Dropped,
        PeerGone,
    }

    static int Main(string[] args)
    {
        string model = "/data/qclr-ort/model/mobilenetv2-12";
        string? labelsFile = null;
        int threads = 4, count = 0;
        bool gcStress = false, fuzz = false, exitAfterWriter = false, showDisplay = false;
        for (int i = 0; i < args.Length; i++)
        {
            bool hasValue = i + 1 < args.Length;
            switch (args[i])
            {
                case "--model" when hasValue: model = args[++i]; break;
                case "--labels" when hasValue: labelsFile = args[++i]; break;
                case "--threads" when hasValue && int.TryParse(args[i + 1], out threads) && threads > 0: i++; break;
                case "--count" when hasValue && int.TryParse(args[i + 1], out count) && count > 0: i++; break;
                case "--gc-stress": gcStress = true; break;
                case "--fuzz": fuzz = true; break;
                case "--exit-after-writer": exitAfterWriter = true; break;
                case "--display": showDisplay = true; break;
                default:
                    Console.WriteLine("usage: Classifier [--model path] [--threads n] [--labels file] [--count n] [--gc-stress] [--fuzz] [--exit-after-writer] [--display]");
                    return 2;
            }
        }

        string[] models = Directory.Exists(model) ? Directory.GetFiles(model, "*.onnx") : File.Exists(model) ? new[] { model } : Array.Empty<string>();
        if (models.Length != 1)
        {
            Console.WriteLine($"[T2] {model}: expected one .onnx file, found {models.Length}");
            return 2;
        }

        if (labelsFile != null && !File.Exists(labelsFile))
        {
            Console.WriteLine($"[T2] {labelsFile} not found: printing class indices");
        }

        labelsFile ??= Path.Combine(AppContext.BaseDirectory, "synset.txt");
        string[]? labels = File.Exists(labelsFile) ? File.ReadAllLines(labelsFile).Select(Classify.Name).ToArray() : null;
        using var options = new SessionOptions { IntraOpNumThreads = threads, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        using var session = new InferenceSession(models[0], options);
        if (!ShapeFits(session, out string shape))
        {
            Console.WriteLine($"[T2] {Path.GetFileName(models[0])} doesn't fit: {shape}");
            return 2;
        }

        string[] inNames = { session.InputNames.Single() }, outNames = { session.OutputNames.Single() };
        var input = new float[FrameRing.TensorBytes];
        using var inputValue = OrtValue.CreateTensorValueFromMemory(input, new long[] { 1, 3, Side, Side });
        OrtValue[] inValues = { inputValue };
        using var runOptions = new RunOptions();
        var tensor = new byte[FrameRing.TensorBytes];

        using var channel = Channel.Create();
        using var doorbell = new AutoResetEvent(false);
        channel.PulseReceived += (_, pulse) =>
        {
            if (pulse.Code == FrameRing.FrameReadyCode)
            {
                doorbell.Set();
            }
        };
        channel.Start();
        Console.WriteLine($"[T2] ready pid={channel.ProcessId} chid={channel.ChannelId} threads={threads} model={Path.GetFileName(models[0])}");
        var counters = new Timer(_ => Counters(), null, 2000, 2000);
        Display? display = null;
        if (showDisplay)
        {
            try
            {
                display = Display.Open();
                Console.WriteLine($"[T2] display {display.Width}x{display.Height}");
            }
            catch (Exception e) when (e is DisplayException or InvalidOperationException)
            {
                Console.WriteLine($"[T2] no display: {e.Message}");
            }
        }

        var times = new List<double>();
        FrameReader? reader = null;
        Connection? link = null;
        bool connected = false;
        int status = 0;
        var firstHello = new Stopwatch();
        try
        {
            while (count == 0 || inferences < count)
            {
                if (link == null)
                {
                    (reader, link) = Hello(reader, channel.ChannelId);
                    if (link == null)
                    {
                        if (exitAfterWriter && connected && !FrameReader.Exists())
                        {
                            Console.WriteLine("[T2] CameraFeed's memory is gone: exiting");
                            break;
                        }

                        Thread.Sleep(200);
                        continue;
                    }

                    if (!connected)
                    {
                        firstHello.Start();
                    }

                    connected = true;
                }

                if (!doorbell.WaitOne(3000))
                {
                    // no doorbell for 3 s: say hello again, to the same CameraFeed or a new one
                    Rehello(ref reader, ref link);
                    continue;
                }

                if (fuzz)
                {
                    // a doorbell means CameraFeed accepted the hello
                    status = Fuzzer.Run(reader!, link, channel.ChannelId, tensor, firstHello);
                    break;
                }

                // a skipped read or an ORT failure is retried up to 3 times, 5 ms apart, rather than waiting a whole
                // credit timeout
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (!reader!.TryRead(tensor, out uint frameSeq, out long completedNs, out var skip))
                    {
                        skips++;
                        torn += skip == FrameReader.Skip.Torn ? 1 : 0;
                        Thread.Sleep(5);
                        continue;
                    }

                    Sent sent;
                    try
                    {
                        sent = Infer(session, runOptions, inNames, inValues, outNames, input, tensor, labels, link, frameSeq, completedNs, times);
                    }
                    catch (OnnxRuntimeException e)
                    {
                        ortErrors++;
                        Console.WriteLine($"[T2] inference failed: {e.Message}");
                        Thread.Sleep(5);
                        continue;
                    }

                    if (sent == Sent.PeerGone)
                    {
                        Rehello(ref reader, ref link);
                    }

                    if (display != null && sent == Sent.Sent)
                    {
                        Draw(display, tensor, labels);
                    }

                    if (gcStress)
                    {
                        Stress();
                    }

                    break;
                }
            }
        }
        finally
        {
            stopped = true;
            counters.Dispose();
            link?.Dispose();
            reader?.Dispose();
            display?.Dispose();
        }

        times.Sort();
        Console.WriteLine($"[T2] summary inferences={inferences} skips={skips} torn={torn} ort_errors={ortErrors} bad_outputs={badOutputs} "
            + $"send_errors={sendErrors} hellos={hellos} rehellos={rehellos} gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} "
            + $"infer_ms_median={(times.Count > 0 ? times[times.Count / 2] : 0):F1} infer_ms_max={(times.Count > 0 ? times[^1] : 0):F1}"
            + (showDisplay ? $" post_ms_max={postMsMax:F2} slow_posts={slowPosts}" : ""));
        return status;
    }

    // input 1x3x224x224 floats (batch 1 or dynamic), output FrameRing.Classes floats
    static bool ShapeFits(InferenceSession session, out string shape)
    {
        NodeMetadata input = session.InputMetadata.Values.Single(), output = session.OutputMetadata.Values.Single();
        int[] i = input.Dimensions, o = output.Dimensions;
        shape = $"input {input.ElementType.Name}[{string.Join("x", i)}], output {output.ElementType.Name}[{string.Join("x", o)}]";
        bool inputFits = input.ElementType == typeof(float) && i.Length == 4 && (i[0] == 1 || i[0] == -1) && i[1] == 3 &&
            i[2] == Side && i[3] == Side;
        bool outputFits = output.ElementType == typeof(float) && o.Where(d => d != 1 && d != -1).SequenceEqual(new[] { FrameRing.Classes });
        return inputFits && outputFits;
    }

    // maps the memory if needed and says hello over a new connection; a null link means "not yet". The mapping is kept
    // unless CameraFeed is gone (ESRCH) or replaced, so a transient error (EAGAIN from a full pulse pool) doesn't re-map
    static (FrameReader? Reader, Connection? Link) Hello(FrameReader? reader, int chid)
    {
        reader ??= FrameReader.TryOpen();
        if (reader == null)
        {
            return (null, null);
        }

        Connection? link = null;
        try
        {
            link = Connection.Attach(reader.WriterPid, reader.ResultChid);
            link.SendPulse(FrameRing.HelloCode, chid);
            hellos++;
            lastHelloError = 0;
            Console.WriteLine($"[T2] hello to pid={reader.WriterPid} chid={reader.ResultChid}");
            return (reader, link);
        }
        catch (QnxException e)
        {
            link?.Dispose();
            if (e.Errno != lastHelloError)
            {
                // once per distinct error, not every 200 ms
                Console.WriteLine($"[T2] hello failed: {e.Message}");
                lastHelloError = e.Errno;
            }

            if (e.Errno == ESRCH || !reader.IsCurrent())
            {
                reader.Dispose();
                reader = null;
            }

            return (reader, null);
        }
    }

    // drops the connection, and the mapping too if CameraFeed restarted or went; the next loop says hello
    static void Rehello(ref FrameReader? reader, ref Connection? link)
    {
        rehellos++;
        link?.Dispose();
        link = null;
        if (reader != null && !reader.IsCurrent())
        {
            reader.Dispose();
            reader = null;
        }
    }

    // normalizes, runs the model, and sends the top-1 result
    static Sent Infer(InferenceSession session, RunOptions runOptions, string[] inNames, OrtValue[] inValues, string[] outNames,
        float[] input, byte[] tensor, string[]? labels, Connection link, uint frameSeq, long completedNs, List<double> times)
    {
        if (!Classify.Normalize(tensor, input))
        {
            badOutputs++;
            return Sent.Dropped;
        }

        var watch = Stopwatch.StartNew();
        int best, permille;
        bool fits;
        using (var outputs = session.Run(runOptions, inNames, inValues, outNames))
        {
            fits = Classify.TopOne(outputs[0].GetTensorDataAsSpan<float>(), out best, out permille);
        }

        double inferMs = watch.Elapsed.TotalMilliseconds;
        times.Add(inferMs);
        inferences++;
        if (!fits)
        {
            // a non-finite score: nothing CameraFeed should act on
            badOutputs++;
            return Sent.Dropped;
        }

        try
        {
            link.SendPulse(FrameRing.ResultCode, FrameRing.Pack(best, permille, frameSeq));
        }
        catch (QnxException e) when (e.Errno == EBADF || e.Errno == ENXIO || e.Errno == ESRCH)
        {
            Console.WriteLine("[T2] CameraFeed gone: saying hello again");
            return Sent.PeerGone;
        }
        catch (QnxException)
        {
            // EAGAIN while CameraFeed's pulse pool is full, for instance: the result is dropped
            sendErrors++;
            return Sent.Dropped;
        }

        double e2eMs = (IpcDiagnostics.NowNanoseconds - completedNs) / 1e6;
        (lastBest, lastPermille, lastFrame, lastInferMs, lastE2eMs) = (best, permille, frameSeq, (int)inferMs, (int)e2eMs);
        string name = labels != null && best < labels.Length ? $" ({labels[best]})" : "";
        Console.WriteLine($"[T2] result frame={frameSeq} class={best}{name} score={permille} infer_ms={inferMs:F1} e2e_ms={e2eMs:F1}");
        return Sent.Sent;
    }

    // the frame just classified at 2x on the left, the result on the right; no allocation (labels are already strings,
    // numbers go through DrawNumber)
    static void Draw(Display display, byte[] tensor, string[]? labels)
    {
        Canvas c = display.Canvas;
        const int Scale = 2, Gap = 16;
        int left = Gap + Side * Scale + Gap, line = 0;
        c.Clear(0x101820);
        c.DrawRgb(Gap, Gap, Side, Side, tensor, 0, Scale);
        c.DrawRectangle(Gap - 1, Gap - 1, Side * Scale + 2, Side * Scale + 2, 0x808080);

        c.DrawText(left, Gap, "QCLR Bull Fight", 0xFFFFFF, 2);
        c.DrawText(left, Gap + 24, "Tier 2: Mono + ONNX", 0xA0A0A0, 1);
        line = Gap + 56;
        string label = labels != null && lastBest >= 0 && lastBest < labels.Length ? labels[lastBest] : "?";
        int fit = Math.Max(1, (c.Width - left - Gap) / Canvas.MeasureText(1, 3));
        if (label.Length <= fit)
        {
            c.DrawText(left, line, label, 0xFFFF00, 3);
        }
        else
        {
            int n = Math.Min(Math.Min(fit, label.Length), labelChars.Length);
            for (int i = 0; i < n; i++)
            {
                labelChars[i] = label[i];
            }

            c.DrawText(left, line, labelChars, n, 0xFFFF00, 3);
        }

        line += 40;
        Row(c, left, ref line, "class", lastBest, "");
        Row(c, left, ref line, "score", lastPermille / 10, "%");
        Row(c, left, ref line, "infer", lastInferMs, " ms");
        Row(c, left, ref line, "e2e", lastE2eMs, " ms");
        Row(c, left, ref line, "frame", (int)lastFrame, "");
        Row(c, left, ref line, "count", (int)inferences, "");

        display.Post();
        postMsMax = Math.Max(postMsMax, display.LastPostMs);
        if (display.LastPostMs > 5)
        {
            slowPosts++;
        }
    }

    static void Row(Canvas c, int x, ref int y, string name, int value, string unit)
    {
        c.DrawText(x, y, name, 0xA0A0A0, 2);
        int at = x + Canvas.MeasureText(7, 2);
        int digits = c.DrawNumber(at, y, value, 0xFFFFFF, 2);
        c.DrawText(at + Canvas.MeasureText(digits, 2), y, unit, 0xFFFFFF, 2);
        y += 28;
    }

    static readonly char[] labelChars = new char[64];

    // about 50 MB in 1 MB arrays, kept until all are made, then dropped and collected
    static void Stress()
    {
        var garbage = new List<byte[]>();
        for (int i = 0; i < 50; i++)
        {
            garbage.Add(new byte[1 << 20]);
        }

        garbage.Clear();
        GC.Collect();
    }

    // nothing after the summary: a callback already running when the timer is disposed checks stopped
    static void Counters()
    {
        if (stopped)
        {
            return;
        }

        Console.WriteLine($"[T2] counters now_ns={IpcDiagnostics.NowNanoseconds} inferences={inferences} skips={skips} torn={torn} "
            + $"ort_errors={ortErrors} gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
    }
}
