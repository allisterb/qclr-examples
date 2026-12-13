// Classifier --fuzz (task 0023): once CameraFeed has accepted the hello (its first doorbell), sends the spec's scripted
// set of bad pulses, 200 ms apart, each one CameraFeed must reject for a known reason, then floods it with 10,000
// code-10 pulses. CameraFeed's summary counts each reason; the test tool compares those counts with this list.
//
//   1  class 1000, current frameSeq   range       5  code 9                  code
//   2  score 1001, current frameSeq   range       6  code -5                 kernel
//   3  frameSeq 100 frames stale      window      7a hello, > 1 s after 1st  accepted (replacements +1)
//   4  frameSeq 50 frames ahead       window      7b hello 100 ms after 7a   rate
//   8  1.1 s after 7a, a hello naming chid 9999   connect (connection unchanged)
//   9  10,000 code-10 pulses, varying values, as fast as possible: flood, the rest refused by the pool (EAGAIN here)
//
// Code -5 and the flood go over a connection of the fuzzer's own, by P/Invoke: QClr.Qnx sends codes 0-127 only, and
// would throw an exception for each of the flood's ~10,000 EAGAINs; the raw _r call is as fast as a send gets.
#nullable enable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using QClr.Qnx;
using QClrExamples.Vision;

static class Fuzzer
{
    const int Spacing = 200, FloodCount = 10000, EAGAIN = 11, NoSuchChannel = 9999;
    const uint SideChannel = 0x40000000; // _NTO_SIDE_CHANNEL

    /// <summary>Runs the set; <paramref name="started"/> started just after the first hello. Returns 0, or 1 if a send failed unexpectedly or no frame could be read.</summary>
    public static int Run(FrameReader reader, Connection link, int chid, byte[] tensor, Stopwatch started)
    {
        int coid = ConnectAttach_r(0, reader.WriterPid, reader.ResultChid, SideChannel, 0);
        if (coid < 0)
        {
            Console.WriteLine($"[T2] fuzz: ConnectAttach failed, errno {-coid}");
            return 1;
        }

        try
        {
            Item(1, () => link.SendPulse(FrameRing.ResultCode, FrameRing.Pack(FrameRing.Classes, 500, Current(reader, tensor))));
            Item(2, () => link.SendPulse(FrameRing.ResultCode, FrameRing.Pack(0, 1001, Current(reader, tensor))));
            Item(3, () => link.SendPulse(FrameRing.ResultCode, FrameRing.Pack(0, 500, Current(reader, tensor) - 100)));
            Item(4, () => link.SendPulse(FrameRing.ResultCode, FrameRing.Pack(0, 500, Current(reader, tensor) + 50)));
            Item(5, () => link.SendPulse(9, 0));
            Item(6, () => Check(MsgSendPulse_r(coid, -1, -5, 0)));

            // 7a must come more than 1 s after the first hello, or CameraFeed rate-limits it. Items 1-6 already take
            // 1.2 s after the first doorbell, so this wait is a guard that is normally 0
            Thread.Sleep((int)Math.Max(0, 1200 - started.ElapsedMilliseconds));
            var sevenA = Stopwatch.StartNew();
            Item(7, () => link.SendPulse(FrameRing.HelloCode, chid), "7a");
            Thread.Sleep(100);
            Item(7, () => link.SendPulse(FrameRing.HelloCode, chid), "7b");
            Thread.Sleep((int)Math.Max(0, 1100 - sevenA.ElapsedMilliseconds));
            Item(8, () => link.SendPulse(FrameRing.HelloCode, NoSuchChannel));
            Thread.Sleep(Spacing);

            int sent = 0, refused = 0, failed = 0, lastError = 0;
            for (int i = 0; i < FloodCount; i++)
            {
                // varying values, so the kernel can't merge them
                int error = Math.Abs(MsgSendPulse_r(coid, -1, FrameRing.FloodCode, i + 1));
                if (error == 0)
                {
                    sent++;
                }
                else if (error == EAGAIN)
                {
                    refused++;
                }
                else
                {
                    failed++;
                    lastError = error;
                }
            }

            Console.WriteLine($"[T2] fuzz item=9 flood sent={sent} eagain={refused} errors={failed} last_error={lastError}");
            return failed == 0 ? 0 : 1;
        }
        catch (QnxException e)
        {
            Console.WriteLine($"[T2] fuzz: a send failed: {e.Message}");
            return 1;
        }
        catch (TimeoutException)
        {
            Console.WriteLine("[T2] fuzz: no frame could be read for 1 s");
            return 1;
        }
        finally
        {
            ConnectDetach_r(coid);
        }
    }

    static void Item(int number, Action send, string? name = null)
    {
        send();
        Console.WriteLine($"[T2] fuzz item={name ?? number.ToString()} sent");
        if (number < 7)
        {
            Thread.Sleep(Spacing);
        }
    }

    // the newest published frameSeq; a writer that died mid-publish leaves seq odd, so this gives up after 1 s
    static uint Current(FrameReader reader, byte[] tensor)
    {
        var waited = Stopwatch.StartNew();
        uint frameSeq;
        while (!reader.TryRead(tensor, out frameSeq, out _, out _))
        {
            if (waited.ElapsedMilliseconds > 1000)
            {
                throw new TimeoutException();
            }

            Thread.Sleep(1);
        }

        return frameSeq;
    }

    static void Check(int result)
    {
        if (result != 0)
        {
            throw new QnxException("MsgSendPulse", Math.Abs(result));
        }
    }

    // the _r forms return an errno (QNX negates it) instead of setting errno
    [DllImport("libc")]
    static extern int ConnectAttach_r(uint nd, int pid, int chid, uint index, int flags);

    [DllImport("libc")]
    static extern int ConnectDetach_r(int coid);

    [DllImport("libc")]
    static extern int MsgSendPulse_r(int coid, int priority, int code, long value);
}
