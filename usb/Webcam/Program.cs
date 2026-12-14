// A USB webcam (UVC, e.g. a Logitech C270) streamed by a Tier 0 program under QNX, through libusbdi alone: no QNX
// camera stack, no heap, no GC, and no unsafe code (the project sets AllowUnsafeBlocks false). Frames are reassembled
// into this program's own static storage, sized here at compile time (see FrameStorage), and come back as read-only,
// bounds-checked spans of it. The camera's other memory (libusbdi's DMA pool and URBs) is reserved once, by Open.
//
// Allocation is checked by the compiler (QCLR2010): Open, Start, Stop and Close are [Allocates], so only a method
// marked [Allocates] may call them. Main is that start-up and shutdown code; Stream, the loop, isn't marked, so the
// build proves it reaches no allocation through C# (QClr.Usb's shim and libusbdi are trusted to be marked right).
//
//   Webcam [width height fps frames [out.ppm]]     defaults 320 240 15 100, no image
//
// Prints the camera's modes, the chosen alternate setting, the frame rate over the run, frame age, drops and overruns,
// and writes the last frame as a PPM image (YUY2 converted to RGB in C#) right after the Next that returned it.
// Runs as root. Only one client may attach to the camera: stop the Sensor Framework service or libcapture first.
// libusbdi's event thread runs at priority 15, above this program's 10: compute here slower than the frame rate fills
// the buffer ring (counted as overruns) but loses nothing at the bus. Compute above 15 lasting more than one URB (8 ms)
// would (bus losses); "dropped" counts only frames the reassembler saw partly.
using System;
using System.Runtime.CompilerServices;
using QClr.Rt;
using QClr.Rt.Qnx;
using QClr.Usb.Video;

// Two 640x480 YUY2 frames: the largest mode this example streams. A static field of an inline array lands in .bss,
// so its size shows in the program's section headers and nothing allocates it at run time.
[InlineArray(640 * 480 * 2 * 2)]
struct FrameStorage
{
    private byte element;
}

static class Program
{
    static FrameStorage storage;

    // the widest frame: its RGB row (3 bytes a pixel) goes on the stack
    const int MaxWidth = 4096;

    // exit status when the image file can't be created or written
    const int ImageFailed = 3;

    // start-up and shutdown: the only place the camera's resources are reserved and freed
    [Allocates]
    static int Main()
    {
        int width = 320, height = 240, fps = 15, count = 100;
        int arguments = Runtime.ArgumentCount;
        if (arguments != 1 && !((arguments == 5 || arguments == 6) && Parse(1, out width) && Parse(2, out height) &&
            Parse(3, out fps) && Parse(4, out count) && count > 0 && width <= MaxWidth))
        {
            Runtime.WriteLine("usage: Webcam [width height fps frames [out.ppm]]");
            return 2;
        }

        // the image file is opened here, at start-up: Stream only writes to it
        var image = default(FileWriter);
        if (arguments == 6)
        {
            Check(FileWriter.Create(Runtime.Argument(5), out image), "creating the image file");
        }

        using (image)
        {
            return Run(width, height, fps, count, image);
        }
    }

    [Allocates]
    static int Run(int width, int height, int fps, int count, in FileWriter image)
    {
        UvcCamera.Open(0, 2000, out var camera).Check();
        using (camera)
        {
            PrintModes(camera);
            camera.Start(width, height, fps, out var stream).Check();
            using (stream)
            {
                Runtime.Write("streaming ");
                Runtime.Write(width);
                Runtime.Write("x");
                Runtime.Write(height);
                Runtime.Write(" @ ");
                Runtime.Write(fps);
                Runtime.Write(": alt ");
                Runtime.Write(stream.AltSetting);
                Runtime.Write(", ");
                Runtime.Write(stream.PacketSize);
                Runtime.Write(" bytes per packet, ");
                Runtime.Write(stream.FrameSize);
                Runtime.WriteLine(" bytes per frame");

                Stream(stream, width, height, count, image);

                // explicitly, so a stop that times out (resources leaked) fails the run instead of passing unseen
                long stopStart = Clock.MonotonicNanoseconds;
                stream.Stop().Check();
                Runtime.Write("stopped in ");
                Runtime.Write((Clock.MonotonicNanoseconds - stopStart) / 1000);
                Runtime.WriteLine(" us");
            }

            camera.Close().Check();
        }

        return 0;
    }

    // the steady state: not [Allocates], so calling Open, Start, Stop or Close here (or anything that does) fails the
    // build with QCLR2010
    static void Stream(in UvcStream stream, int width, int height, int count, in FileWriter image)
    {
        long first = 0, last = 0, maxAge = 0, ageSum = 0;
        uint dropped = 0, checksum = 0;
        // one RGB row, on the stack (Main keeps width at most MaxWidth)
        Span<byte> row = stackalloc byte[width * 3];
        for (int i = 0; i < count; i++)
        {
            stream.Next(3000, storage, out ReadOnlySpan<byte> frame, out var info).Check();
            long now = Clock.MonotonicNanoseconds;
            long age = now - info.CompletedNs;
            if (i == 0)
            {
                first = now;
            }

            last = now;
            maxAge = age > maxAge ? age : maxAge;
            ageSum += age;
            dropped += info.DroppedBefore;
            // touch the frame through the span: bounds-checked reads, no pointers
            checksum = checksum * 31 + frame[0] + frame[frame.Length / 2] + frame[frame.Length - 1];
            // the last frame, written while it's still the stream's latest (after the timing, so not in its age)
            if (i == count - 1 && image.IsOpen)
            {
                Check(WritePpm(image, frame, width, height, row), "writing the image");
            }
        }

        stream.GetStats(out var stats).Check();
        Runtime.Write("frames ");
        Runtime.Write(count);
        Runtime.Write(", ");
        long span = last - first;
        Runtime.Write(span > 0 ? (count - 1) * 1000000000L / span : 0);
        Runtime.Write(" fps, frame age mean ");
        Runtime.Write(ageSum / count / 1000);
        Runtime.Write(" us max ");
        Runtime.Write(maxAge / 1000);
        Runtime.Write(" us, dropped ");
        Runtime.Write(dropped);
        Runtime.Write(", overruns ");
        Runtime.Write((long)stats.Overruns);
        Runtime.Write(", bus losses ");
        Runtime.Write((long)stats.BusLosses);
        Runtime.Write(", urbs ");
        Runtime.Write((long)stats.Urbs);
        Runtime.Write(", errored packets ");
        Runtime.Write((long)stats.ErroredPackets);
        Runtime.Write(", callback depth ");
        Runtime.Write(stats.MaxCallbackDepth);
        Runtime.Write(", checksum ");
        Runtime.Write(checksum);
        Runtime.WriteLine("");
    }

    static void PrintModes(in UvcCamera camera)
    {
        Span<UvcMode> modes = stackalloc UvcMode[64];
        camera.GetModes(modes, out int total).Check();
        Runtime.Write("modes:");
        for (int i = 0; i < total && i < modes.Length; i++)
        {
            if (modes[i].Format == UvcFormat.Yuy2)
            {
                Runtime.Write(" ");
                Runtime.Write(modes[i].Width);
                Runtime.Write("x");
                Runtime.Write(modes[i].Height);
            }
        }

        Runtime.WriteLine(" (YUY2)");
    }

    // A binary PPM (P6) of a YUY2 frame: pixel pairs Y0 U Y1 V, converted with BT.601's integer formulas, one row at
    // a time through row (width * 3 bytes). An errno, 0 on success.
    static int WritePpm(in FileWriter file, ReadOnlySpan<byte> frame, int width, int height, Span<byte> row)
    {
        if (frame.Length < (long)width * height * 2 || row.Length < width * 3 || (width & 1) != 0)
        {
            return Libc.EINVAL;
        }

        int error = file.Write("P6\n");
        error = error != 0 ? error : file.WriteDecimal(width);
        error = error != 0 ? error : file.Write(" ");
        error = error != 0 ? error : file.WriteDecimal(height);
        error = error != 0 ? error : file.Write("\n255\n");
        for (int y = 0; y < height && error == 0; y++)
        {
            var source = frame.Slice(y * width * 2, width * 2);
            for (int x = 0; x < width; x += 2)
            {
                int u = source[x * 2 + 1] - 128, v = source[x * 2 + 3] - 128;
                Rgb(source[x * 2], u, v, row.Slice(x * 3, 3));
                Rgb(source[x * 2 + 2], u, v, row.Slice(x * 3 + 3, 3));
            }

            error = file.Write(row.Slice(0, width * 3));
        }

        return error;
    }

    static void Rgb(int y, int u, int v, Span<byte> pixel)
    {
        int c = 298 * (y - 16) + 128;
        pixel[0] = Clamp((c + 409 * v) >> 8);
        pixel[1] = Clamp((c - 100 * u - 208 * v) >> 8);
        pixel[2] = Clamp((c + 516 * u) >> 8);
    }

    static byte Clamp(int value) => (byte)(value < 0 ? 0 : value > 255 ? 255 : value);

    // fails fast on a FileWriter errno: prints it, and exits with ImageFailed
    static void Check(int error, string what)
    {
        if (error != 0)
        {
            Runtime.Write("Webcam: ");
            Runtime.Write(what);
            Runtime.Write(" failed, errno ");
            Runtime.Write(error);
            Runtime.WriteLine("");
            Runtime.Fail(ImageFailed, "Webcam: image file error");
        }
    }

    static bool Parse(int index, out int value)
    {
        var text = Runtime.Argument(index);
        value = 0;
        if (text.Length == 0 || text.Length > 6)
        {
            return false;
        }

        foreach (byte c in text)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }

            value = value * 10 + (c - '0');
        }

        return true;
    }
}
