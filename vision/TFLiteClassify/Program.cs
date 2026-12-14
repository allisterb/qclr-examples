// TFLiteClassify: classify one image with a TensorFlow Lite image classifier (MobileNet and the like) on QNX, through
// QClr.TFLite and QNX's own libtensorflow-lite.so with the XNNPACK delegate.
//
// Usage: TFLiteClassify --model PATH --labels PATH (--ppm PATH | --rgb PATH --width W --height H)
//                       [--top 5] [--threads 4] [--no-xnnpack] [--runs 1]
//
// The image is a binary PPM (P6, 8-bit) or raw RGB bytes: no JPEG or PNG decoder, so convert first (on a PC, for
// example `magick photo.jpg frame.ppm`). It is resized to the model's input with bilinear filtering. A float model gets
// each channel scaled to 0..1 (as QNX's MobileNet codelab does); a uint8 model gets the bytes as they are; an int8
// model gets them minus 128. Scores are printed as the model gives them (dequantized for quantized models), with
// labels from a file of one name per line in the model's order. --runs times that many invokes after the first.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using QClr.TFLite;

namespace QClrExamples.Vision;

internal static class Program
{
    #region Methods

    private static int Main(string[] args)
    {
        Dictionary<string, string> a;
        try
        {
            a = Args(args);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"{e.Message}\n{Usage}");
            return 2;
        }
        string Get(string k, string d) => a.TryGetValue(k, out var v) ? v : d;
        if (!a.ContainsKey("model") || !a.ContainsKey("labels") || a.ContainsKey("ppm") == a.ContainsKey("rgb"))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        if (!TryCount(Get("top", "5"), out var top) || !TryCount(Get("threads", "4"), out var threads)
            || !TryCount(Get("runs", "1"), out var runs) || !int.TryParse(Get("width", "0"), out var rgbWidth)
            || !int.TryParse(Get("height", "0"), out var rgbHeight))
        {
            Console.Error.WriteLine($"--top, --threads and --runs are counts from 1, --width and --height numbers\n{Usage}");
            return 2;
        }

        var (width, height, rgb) = a.TryGetValue("ppm", out var ppm) ? ReadPpm(ppm) : ReadRgb(a["rgb"], rgbWidth, rgbHeight);
        var labels = File.ReadAllLines(a["labels"]);

        using var model = Model.FromFile(a["model"]);
        using var interpreter = new Interpreter(model, new InterpreterOptions { Threads = threads, XnnPack = !a.ContainsKey("no-xnnpack") });
        Tensor input = interpreter.Inputs[0], output = interpreter.Outputs[0];
        if (input.Shape.Length != 4 || input.Shape[0] != 1 || input.Shape[3] != 3)
        {
            Console.Error.WriteLine($"expected an image classifier with a [1,H,W,3] input, not {input}");
            return 2;
        }
        int inH = input.Shape[1], inW = input.Shape[2];
        var resized = Resize(rgb, width, height, inW, inH);
        Console.WriteLine($"TFLite {TFLiteRuntime.Version}; {input} -> {output}; image {width}x{height} -> {inW}x{inH}");

        // converted once into the input's type, so the timed loop is only the copy and Invoke (which allocate nothing)
        Action copyIn = input.Type switch
        {
            TensorType.Float32 => Copier(input, resized.Select(b => b / 255f).ToArray()),
            TensorType.UInt8 => Copier(input, resized),
            TensorType.Int8 => Copier(input, resized.Select(b => (sbyte)(b - 128)).ToArray()),
            _ => throw new NotSupportedException($"input type {input.Type}"),
        };
        var timer = Stopwatch.StartNew();
        copyIn();
        interpreter.Invoke();
        var firstMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        for (var r = 1; r < runs; r++)
        {
            copyIn();
            interpreter.Invoke();
        }
        var scores = Scores(output);
        var meanMs = runs > 1 ? timer.Elapsed.TotalMilliseconds / (runs - 1) : firstMs;

        foreach (var i in Enumerable.Range(0, scores.Length).OrderByDescending(i => scores[i]).Take(top))
        {
            Console.WriteLine($"{scores[i],10:0.0000}  {i,5}  {(i < labels.Length ? labels[i] : "?")}");
        }
        Console.WriteLine(runs > 1
            ? $"first invoke {firstMs:0.0} ms; mean of the next {runs - 1}: {meanMs:0.0} ms"
            : $"first invoke {firstMs:0.0} ms");
        return 0;
    }

    /// <summary>An action copying data (already in the input's element type) into input.</summary>
    private static Action Copier<T>(Tensor input, T[] data) where T : unmanaged => () => input.CopyFrom<T>(data);

    private static bool TryCount(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 1;

    /// <summary>The output as floats, dequantized for uint8 and int8 outputs.</summary>
    private static float[] Scores(Tensor output)
    {
        switch (output.Type)
        {
            case TensorType.Float32:
                var f = new float[output.ByteSize / 4];
                output.CopyTo<float>(f);
                return f;
            case TensorType.UInt8:
                var u = new byte[output.ByteSize];
                output.CopyTo<byte>(u);
                return u.Select(v => output.Quantization.ToReal(v)).ToArray();
            case TensorType.Int8:
                var s = new sbyte[output.ByteSize];
                output.CopyTo<sbyte>(s);
                return s.Select(v => output.Quantization.ToReal(v)).ToArray();
            default:
                throw new NotSupportedException($"output type {output.Type}");
        }
    }

    /// <summary>Bilinear resize of packed RGB, pixel centres aligned.</summary>
    private static byte[] Resize(byte[] src, int w, int h, int outW, int outH)
    {
        var dst = new byte[outW * outH * 3];
        for (var y = 0; y < outH; y++)
        {
            var fy = Math.Clamp((y + 0.5f) * h / outH - 0.5f, 0f, h - 1f);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, h - 1);
            var wy = fy - y0;
            for (var x = 0; x < outW; x++)
            {
                var fx = Math.Clamp((x + 0.5f) * w / outW - 0.5f, 0f, w - 1f);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, w - 1);
                var wx = fx - x0;
                for (var c = 0; c < 3; c++)
                {
                    float p00 = src[(y0 * w + x0) * 3 + c], p01 = src[(y0 * w + x1) * 3 + c];
                    float p10 = src[(y1 * w + x0) * 3 + c], p11 = src[(y1 * w + x1) * 3 + c];
                    var v = (p00 * (1 - wx) + p01 * wx) * (1 - wy) + (p10 * (1 - wx) + p11 * wx) * wy;
                    dst[(y * outW + x) * 3 + c] = (byte)Math.Clamp(MathF.Round(v), 0f, 255f);
                }
            }
        }
        return dst;
    }

    private static (int, int, byte[]) ReadRgb(string path, int width, int height)
    {
        var data = File.ReadAllBytes(path);
        if (width <= 0 || height <= 0 || data.Length != (long)width * height * 3)
        {
            throw new InvalidDataException($"{path} is {data.Length} bytes: give --width and --height with width × height × 3 = its size");
        }
        return (width, height, data);
    }

    /// <summary>A binary PPM: "P6", width, height, maxval 255 (whitespace and # comments between), then RGB bytes.</summary>
    private static (int, int, byte[]) ReadPpm(string path)
    {
        var data = File.ReadAllBytes(path);
        var pos = 0;
        string Token()
        {
            while (pos < data.Length && (char.IsWhiteSpace((char)data[pos]) || data[pos] == '#'))
            {
                if (data[pos] == '#')
                {
                    while (pos < data.Length && data[pos] != '\n') pos++;
                }
                else
                {
                    pos++;
                }
            }
            var start = pos;
            while (pos < data.Length && !char.IsWhiteSpace((char)data[pos])) pos++;
            return Encoding.ASCII.GetString(data, start, pos - start);
        }
        if (Token() != "P6" || !int.TryParse(Token(), out var w) || !int.TryParse(Token(), out var h) || Token() != "255"
            || w <= 0 || h <= 0)
        {
            throw new InvalidDataException($"{path} isn't an 8-bit binary PPM (P6, maxval 255)");
        }
        pos++; // the one whitespace byte after maxval
        if (data.Length - pos != (long)w * h * 3)
        {
            throw new InvalidDataException($"{path}: a {w}x{h} PPM needs {w * h * 3} bytes of pixels, not {data.Length - pos}");
        }
        return (w, h, data[pos..]);
    }

    private static Dictionary<string, string> Args(string[] args)
    {
        var a = new Dictionary<string, string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"unexpected '{args[i]}'");
            }
            var key = args[i][2..];
            if (key == "no-xnnpack")
            {
                a[key] = "";
            }
            else if (i + 1 < args.Length)
            {
                a[key] = args[++i];
            }
            else
            {
                throw new ArgumentException($"--{key} needs a value");
            }
        }
        return a;
    }

    #endregion

    #region Fields

    private const string Usage = "usage: TFLiteClassify --model PATH --labels PATH (--ppm PATH | --rgb PATH --width W --height H) " +
                                 "[--top 5] [--threads 4] [--no-xnnpack] [--runs 1]";

    #endregion
}
