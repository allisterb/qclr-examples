// Hello: draws on the Raspberry Pi's HDMI display with QClr.PiHw.Framebuffer (task 0026).
//
// Usage: Hello [seconds]   (default 20)
//
// Shows red, green and blue swatches with their names (if a name doesn't match its colour, red and blue are swapped),
// a title, a frame counter and a block moving across, redrawn every frame. Prints the display's size, the frame rate
// and the slowest post.
using System;
using System.Diagnostics;
using QClr.PiHw.Framebuffer;

namespace QClrExamples.Screen
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            int seconds = args.Length > 0 && int.TryParse(args[0], out int s) && s > 0 ? s : 20;
            Display display;
            try
            {
                display = Display.Open();
            }
            catch (Exception e) when (e is DisplayException or InvalidOperationException)
            {
                Console.Error.WriteLine("no display: " + e.Message);
                return 1;
            }

            using (display)
            {
                Canvas canvas = display.Canvas;
                Console.WriteLine($"display {display.Width}x{display.Height} write_combined={(display.WriteCombined ? 1 : 0)}");
                var watch = Stopwatch.StartNew();
                int frames = 0;
                double slowest = 0;
                int swatch = display.Width / 4;
                while (watch.Elapsed.TotalSeconds < seconds)
                {
                    canvas.Clear(0x101820);
                    canvas.DrawText(16, 16, "QCLR on QNX", 0xFFFFFF, 4);
                    canvas.DrawText(16, 56, "C# Mono, firmware framebuffer", 0xA0A0A0, 2);

                    canvas.FillRectangle(16, 100, swatch, 80, 0xFF0000);
                    canvas.DrawText(24, 132, "RED", 0xFFFFFF, 2);
                    canvas.FillRectangle(32 + swatch, 100, swatch, 80, 0x00FF00);
                    canvas.DrawText(40 + swatch, 132, "GREEN", 0x000000, 2);
                    canvas.FillRectangle(48 + 2 * swatch, 100, swatch, 80, 0x0000FF);
                    canvas.DrawText(56 + 2 * swatch, 132, "BLUE", 0xFFFFFF, 2);

                    canvas.DrawText(16, 210, "frame", 0xFFFF00, 3);
                    canvas.DrawNumber(16 + Canvas.MeasureText(6, 3), 210, frames, 0xFFFF00, 3);

                    int x = (frames * 6) % Math.Max(1, display.Width - 60);
                    canvas.FillRectangle(x, display.Height - 90, 60, 60, 0xFF8000);
                    canvas.DrawRectangle(0, 0, display.Width, display.Height, 0x808080);

                    display.Post();
                    slowest = Math.Max(slowest, display.LastPostMs);
                    frames++;
                }
                Console.WriteLine($"frames={frames} fps={frames / watch.Elapsed.TotalSeconds:F1} slowest_post_ms={slowest:F2}");
            }
            return 0;
        }
    }
}
