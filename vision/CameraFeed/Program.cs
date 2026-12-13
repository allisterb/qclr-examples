// The real-time half of the hybrid vision example (task 0023), a Tier 0 program: no GC, no heap after start-up, and no
// unsafe code in its own source (CS0227; the libraries it links have some). It streams the webcam at 320x240 @ 15
// through QClr.Usb, center-crops and scales each frame to a 224x224
// RGB tensor straight into a slot of the sealed shared memory /qclr-vision (FrameRing's layout, a seqlock per slot),
// and rings Tier 2's doorbell with a pulse. Tier 2 (Classifier, Mono) sends back a hello and results as pulses; each is
// validated here before it counts: the sender comes from the kernel, never from a pulse's value.
//
// Tier 0 never blocks on Tier 2: it only sends pulses, only polls its channel (a passed deadline), handles at most 8
// pulses a frame, and keeps one doorbell outstanding. Its channel has its own pool of 16 pulses, so a flood is refused
// at the sender. Connecting to and disconnecting from Tier 2 are [Allocates]: the frame loop (Run, unmarked) returns to
// Main for them, so the build proves (QCLR2010) the loop reaches no allocation through C#.
//
// With --track it also follows a red object with the PiCar-X camera head (the webcam sits in its bracket): after each
// frame's timed steps it finds the red pixels' centre by colour (RedFinder) and steps the pan and tilt servos towards
// it through the Robot HAT on /dev/i2c1 (the PanTilt library, whose I2C bus is unsafe code), a closed loop like
// SunFounder's Bull Fight. The I2C driver must be running. The head is centred at start, and centred and released at
// the end. While tracking, SIGHUP, SIGINT, SIGQUIT, SIGPIPE and SIGTERM are held: one ends the run at the next frame,
// cleanly. SIGKILL, or a fail-fast (a camera error), leaves the head holding its last angle until the next run centres
// it (or the HAT's RST). After Fps (15) failed servo writes in a row, tracking stops and the frames go on.
//
//   CameraFeed [frames] [--priority n] [--track] [--red n]
//       defaults 900 frames (60 s), SCHED_FIFO 14; --red is the least Cr - 128 counted as red (1-127, default 40)
//
// Prints the last accepted result of each frame (one write, after the frame's timed steps), with --track a tracking
// line every second, then frame age and publish time (p50, p99, max) and every counter. Runs as root.
using System;
using QClr.Rt;
using QClr.Rt.Qnx;
using QClr.Usb.Video;
using QClrExamples.Vision;

// Two 320x240 YUY2 frames for Next.
[System.Runtime.CompilerServices.InlineArray(Program.Width * Program.Height * 2 * 2)]
struct FrameStorage
{
    private byte element;
}

// frameSeq -> what was published there (FrameRing.CheckResult's table), and when its frame completed
[System.Runtime.CompilerServices.InlineArray(FrameRing.TableSize)]
struct SeqTable
{
    private uint element;
}

[System.Runtime.CompilerServices.InlineArray(FrameRing.TableSize)]
struct TimeTable
{
    private long element;
}

// 10 us buckets up to 100 ms, then one overflow bucket
[System.Runtime.CompilerServices.InlineArray(Program.Buckets + 1)]
struct Histogram
{
    private uint element;
}

// one counter per Reject reason
[System.Runtime.CompilerServices.InlineArray((int)Reject.Connect + 1)]
struct RejectCounts
{
    private long element;
}

// one result line, formatted before its single write
[System.Runtime.CompilerServices.InlineArray(128)]
struct LineBuffer
{
    private byte element;
}

enum Outcome
{
    Continue,
    Done,
    Reconnect,
    Disconnect,
}

// the loop's state, passed by reference between Main and Run
struct Feed
{
    public int Count, Frames, Channel, OwnPid, Coid, HelloScoid, PendingPid, PendingChid, PendingScoid;
    public uint FrameSeq, DoorbellSeq, ShownSeq;
    public bool CreditBusy, HelloSeen, Show;
    public int ShownValue;
    public long ShownLatency;
    public long First, Last, CreditSince, LastHelloNs, MaxAge, MaxPublish, MaxReconnect, Dropped, Accepted, Backlog,
        CreditTimeouts, Connects, Replacements, Disconnects, SendErrors, ReceiveErrors;

    // --track: the threshold, the head's angles (tenths of a degree), the last frame's find, and counters
    public bool Tracking, Holding, Signalled;
    public int RedThreshold, PanTenths, TiltTenths, TrackX, TrackY, TrackSamples, ServoFailures;
    public long MaxTrack, Seen, Moves, ServoErrors;
}

static class Program
{
    public const int Width = 320, Height = 240, Fps = 15;
    public const int Buckets = 10000;
    const long BucketNs = 10000, Second = 1000000000L;
    const int DefaultPriority = 14, Tier2Priority = 10, PulseBudget = 8, PulsePool = 16;
    const int EBADF = 9, ENXIO = 6, ETIMEDOUT = 260;

    // tracking: at least MinSamples red pairs; a step is the centre's offset in pixels × Gain / 1000 tenths, none
    // within DeadBand pixels, at most MaxStep; the head stays within ±Limit
    const int DefaultRed = 40, MinSamples = 30, Gain = 500, DeadBand = 10, MaxStep = 30, Limit = 350;
    // on the PiCar-X head (checked on the Pi with the webcam upright in the bracket) a positive pan turns left and a
    // positive tilt looks down, so an object right of or below the centre needs a negative pan or a positive tilt
    const int PanSign = -1, TiltSign = 1;
    const string HatBus = "/dev/i2c1";

    // exit status for a failed start-up step (the camera's own failures use UvcErrorExtensions.FailReason)
    const int StartFailed = 3;

    static FrameStorage storage;
    static SeqTable published;
    static TimeTable completed;
    static Histogram ages, publishes, tracks;
    static RejectCounts rejects;
    static LineBuffer lineBuffer;

    // start-up, reconnects and shutdown: everything that reserves or frees a resource
    [Allocates]
    static int Main()
    {
        int count = 900, priority = DefaultPriority, red = DefaultRed;
        bool tracking = false;
        if (!ParseArguments(ref count, ref priority, ref tracking, ref red))
        {
            Runtime.WriteLine("usage: CameraFeed [frames] [--priority n] [--track] [--red n]");
            return 2;
        }

        if (tracking)
        {
            // held before the camera starts its threads, which inherit the mask
            Require(StopSignals.Hold(), "holding the stop signals");
            Require(PanTilt.Open(HatBus), "opening the Robot HAT on /dev/i2c1");
            Require(PanTilt.Move(0, 0), "centring the camera head");
        }

        UvcCamera.Open(0, 2000, out var camera).Check();
        using (camera)
        {
            camera.Start(Width, Height, Fps, out var stream).Check();
            using (stream)
            {
                var feed = default(Feed);
                feed.Count = count;
                feed.Tracking = tracking;
                feed.Holding = tracking;
                feed.RedThreshold = red;
                feed.OwnPid = Process.Id;
                feed.Coid = -1;
                feed.HelloScoid = -1;
                feed.Channel = Pulses.CreateChannel(true, PulsePool);
                Require(feed.Channel < 0 ? -feed.Channel : 0, "creating the result channel");
                Require(SharedMemory.Create(FrameRing.Name, FrameRing.TotalSize, out var memory), "creating the shared memory");
                WriteHeader(memory, feed.OwnPid, feed.Channel);
                Require(Scheduling.Set(SchedulingPolicy.Fifo, priority), "setting the priority");
                Runtime.Write("[T0] ready pid=");
                Runtime.Write(feed.OwnPid);
                Runtime.Write(" chid=");
                Runtime.Write(feed.Channel);
                Runtime.Write(" priority=");
                Runtime.Write(priority);
                Runtime.Write(" frames=");
                Runtime.Write(count);
                if (tracking)
                {
                    Runtime.Write(" track red=");
                    Runtime.Write(red);
                }

                Runtime.WriteLine("");

                for (var outcome = Run(ref feed, stream, memory); outcome != Outcome.Done; outcome = Run(ref feed, stream, memory))
                {
                    long start = Clock.MonotonicNanoseconds;
                    if (outcome == Outcome.Reconnect)
                    {
                        Reconnect(ref feed);
                    }
                    else
                    {
                        Detach(ref feed);
                        feed.Disconnects++;
                        Runtime.WriteLine("[T0] disconnect");
                    }

                    feed.MaxReconnect = Math.Max(feed.MaxReconnect, Clock.MonotonicNanoseconds - start);
                }

                stream.GetStats(out var stats).Check();
                Summary(feed, stats);
                Detach(ref feed);
                SharedMemory.Unlink(FrameRing.Name);
                stream.Stop().Check();
            }

            camera.Close().Check();
        }

        if (tracking)
        {
            // half a second at the centre width before the pulses stop, so the servos get there
            int error = PanTilt.Move(0, 0);
            long settled = Clock.MonotonicNanoseconds + Second / 2;
            while (Clock.MonotonicNanoseconds < settled && Clock.SleepUntil(settled) != 0)
            {
                // a failed sleep (EINTR, say) is retried until the half second has passed
            }
            int released = PanTilt.Release();
            PanTilt.Close();
            if ((error | released) != 0)
            {
                Runtime.WriteLine("[T0] the camera head wasn't centred and released: reset the HAT (RST)");
            }

            StopSignals.Restore();
        }

        return 0;
    }

    // the steady state, per frame: not [Allocates], so nothing it reaches may reserve memory (QCLR2010)
    static Outcome Run(ref Feed feed, in UvcStream stream, in SharedMemory memory)
    {
        Span<int> columns = stackalloc int[FrameRing.Side];
        while (feed.Frames < feed.Count)
        {
            // a held stop signal (tracking only) ends the run here, so Main centres and releases the head
            // (polled while held, even after tracking stopped on a failing HAT)
            if (feed.Signalled || (feed.Holding && StopSignals.Pending()))
            {
                feed.Signalled = true;
                return Outcome.Done;
            }

            // the first frame after Start may take longer (as in Webcam)
            stream.Next(feed.Frames == 0 ? 3000 : 1000, storage, out ReadOnlySpan<byte> frame, out var info).Check();
            long start = Clock.MonotonicNanoseconds;
            Record(ref ages, start - info.CompletedNs, ref feed.MaxAge);
            feed.First = feed.Frames == 0 ? start : feed.First;
            feed.Last = start;
            feed.Frames++;
            feed.Dropped += info.DroppedBefore;

            uint seq = ++feed.FrameSeq;
            Publish(memory, seq, info.CompletedNs, frame, columns);
            published[(int)(seq & FrameRing.SeqMask)] = seq;
            completed[(int)(seq & FrameRing.SeqMask)] = info.CompletedNs;

            // drain first: a result that arrived during the frame frees the credit for this frame's doorbell
            var outcome = Drain(ref feed, seq);
            if (outcome == Outcome.Continue)
            {
                outcome = Ring(ref feed, seq, start);
            }

            Record(ref publishes, Clock.MonotonicNanoseconds - start, ref feed.MaxPublish);
            // tracking after the timed steps, so frame age and publish time compare with untracked runs
            if (feed.Tracking)
            {
                Track(ref feed, frame);
                if (feed.Frames % Fps == 0)
                {
                    ShowTrack(feed);
                }
            }

            // at most one result line a frame, one write, outside the timed steps
            if (feed.Show)
            {
                Show(ref feed);
            }

            if (outcome != Outcome.Continue)
            {
                return outcome;
            }
        }

        return Outcome.Done;
    }

    // finds the red centre and steps the head towards it; nothing seen, or within the dead band: the head stays
    static void Track(ref Feed feed, ReadOnlySpan<byte> frame)
    {
        long start = Clock.MonotonicNanoseconds;
        bool seen = RedFinder.Find(frame, Width, Height, feed.RedThreshold, MinSamples, out int x, out int y,
            out feed.TrackSamples);
        feed.TrackX = seen ? x : -1;
        feed.TrackY = seen ? y : -1;
        if (seen)
        {
            feed.Seen++;
            int pan = Clamp(feed.PanTenths + PanSign * Step(x - Width / 2), -Limit, Limit);
            int tilt = Clamp(feed.TiltTenths + TiltSign * Step(y - Height / 2), -Limit, Limit);
            if (pan != feed.PanTenths || tilt != feed.TiltTenths)
            {
                if (PanTilt.Move(pan, tilt) == 0)
                {
                    feed.PanTenths = pan;
                    feed.TiltTenths = tilt;
                    feed.Moves++;
                    feed.ServoFailures = 0;
                }
                else
                {
                    feed.ServoErrors++;
                    // a hung bus blocks each write for the driver's timeout: after Fps failed moves in a row, stop trying
                    if (++feed.ServoFailures >= Fps)
                    {
                        feed.Tracking = false;
                        Runtime.Write("[T0] track stopped: the Robot HAT isn't answering\n");
                    }
                }
            }
        }

        Record(ref tracks, Clock.MonotonicNanoseconds - start, ref feed.MaxTrack);
    }

    static int Step(int offset) =>
        offset > -DeadBand && offset < DeadBand ? 0 : Clamp(offset * Gain / 1000, -MaxStep, MaxStep);

    static int Clamp(int value, int low, int high) => value < low ? low : value > high ? high : value;

    // the tracking state as one line, in a single write
    static void ShowTrack(in Feed feed)
    {
        Span<byte> line = lineBuffer;
        int length = 0;
        Append(line, ref length, "[T0] track frame=");
        Append(line, ref length, feed.Frames);
        Append(line, ref length, feed.TrackX < 0 ? " no red" : " x=");
        if (feed.TrackX >= 0)
        {
            Append(line, ref length, feed.TrackX);
            Append(line, ref length, " y=");
            Append(line, ref length, feed.TrackY);
        }

        Append(line, ref length, " samples=");
        Append(line, ref length, feed.TrackSamples);
        Append(line, ref length, " pan=");
        Append(line, ref length, feed.PanTenths);
        Append(line, ref length, " tilt=");
        Append(line, ref length, feed.TiltTenths);
        Append(line, ref length, "\n");
        Runtime.Write(line.Slice(0, length));
    }

    // the seqlock's writer side: seq odd, the slot's fields and data, seq even, then latest
    static void Publish(in SharedMemory memory, uint seq, long completedNs, ReadOnlySpan<byte> frame, Span<int> columns)
    {
        int index = (int)(seq % FrameRing.Slots), slot = FrameRing.SlotOffset(index);
        uint lockSeq = memory.ReadUInt32(slot + FrameRing.SeqOffset);
        memory.WriteUInt32(slot + FrameRing.SeqOffset, lockSeq + 1);
        SharedMemory.Barrier();
        memory.WriteUInt32(slot + FrameRing.FrameSeqOffset, seq);
        memory.WriteUInt32(slot + FrameRing.CompletedOffset, (uint)completedNs);
        memory.WriteUInt32(slot + FrameRing.CompletedOffset + 4, (uint)(completedNs >> 32));
        memory.WriteUInt32(slot + FrameRing.LengthOffset, FrameRing.TensorBytes);
        var data = memory.Bytes.Slice(slot + FrameRing.DataOffset, FrameRing.TensorBytes);
        if (!FrameRing.CropScale(frame, Width, Height, data, columns))
        {
            Runtime.Fail(StartFailed, "CameraFeed: frame size doesn't match the stream");
        }

        SharedMemory.Barrier();
        memory.WriteUInt32(slot + FrameRing.SeqOffset, lockSeq + 2);
        SharedMemory.Barrier();
        memory.WriteUInt32(FrameRing.LatestOffset, (uint)index);
    }

    // the doorbell: takes back a credit unanswered for 1 s, then rings if the credit is free and Tier 2 is connected
    static Outcome Ring(ref Feed feed, uint seq, long now)
    {
        if (feed.CreditBusy && now - feed.CreditSince > Second)
        {
            feed.CreditTimeouts++;
            feed.CreditBusy = false;
        }

        if (feed.CreditBusy || feed.Coid < 0)
        {
            return Outcome.Continue;
        }

        int error = Pulses.Send(feed.Coid, FrameRing.FrameReadyCode, (int)seq, Tier2Priority);
        if (error == 0)
        {
            feed.CreditBusy = true;
            feed.DoorbellSeq = seq;
            feed.CreditSince = now;
        }
        else if (error == EBADF || error == ENXIO)
        {
            return Outcome.Disconnect;
        }
        else
        {
            feed.SendErrors++;
        }

        return Outcome.Continue;
    }

    // at most PulseBudget pulses, each validated; a hello that passes returns Reconnect so Main can connect
    static Outcome Drain(ref Feed feed, uint current)
    {
        for (int n = 0; n < PulseBudget; n++)
        {
            int error = Pulses.ReceiveAnyUntil(feed.Channel, 0, out int code, out int value, out int scoid);
            if (error != 0)
            {
                feed.ReceiveErrors += error == ETIMEDOUT ? 0 : 1;
                return Outcome.Continue;
            }

            var reason = FrameRing.CheckCode(code);
            if (reason == Reject.None && code == FrameRing.HelloCode)
            {
                reason = Hello(ref feed, value, scoid);
                if (reason == Reject.None)
                {
                    return Outcome.Reconnect;
                }
            }
            else if (reason == Reject.None)
            {
                reason = FrameRing.CheckResult(value, scoid, feed.HelloScoid, current, published, out uint frameSeq);
                if (reason == Reject.None)
                {
                    Accept(ref feed, value, frameSeq);
                }
            }

            rejects[(int)reason] += reason == Reject.None ? 0 : 1;
        }

        // the whole budget was used: more may be waiting (or the queue held exactly PulseBudget)
        feed.Backlog++;
        return Outcome.Continue;
    }

    // a hello's sender pid comes from the kernel; at most one is acted on a second
    static Reject Hello(ref Feed feed, int chid, int scoid)
    {
        int pid = Pulses.SenderPid(scoid);
        long now = Clock.MonotonicNanoseconds;
        if (pid < 0)
        {
            return Reject.Kernel;
        }

        if (pid == 0 || pid == feed.OwnPid)
        {
            return Reject.Sender;
        }

        if (feed.HelloSeen && now - feed.LastHelloNs < Second)
        {
            return Reject.Rate;
        }

        feed.HelloSeen = true;
        feed.LastHelloNs = now;
        feed.PendingPid = pid;
        feed.PendingChid = chid;
        feed.PendingScoid = scoid;
        return Reject.None;
    }

    static void Accept(ref Feed feed, int value, uint frameSeq)
    {
        feed.Accepted++;
        if (feed.CreditBusy && FrameRing.Answers(frameSeq, feed.DoorbellSeq))
        {
            feed.CreditBusy = false;
        }

        // kept for Show: the frame's newest result is the one printed
        feed.Show = true;
        feed.ShownSeq = frameSeq;
        feed.ShownValue = value;
        feed.ShownLatency = Clock.MonotonicNanoseconds - completed[(int)(frameSeq & FrameRing.SeqMask)];
    }

    // the frame's last accepted result as one line, in a single write
    static void Show(ref Feed feed)
    {
        feed.Show = false;
        Span<byte> line = lineBuffer;
        int length = 0;
        Append(line, ref length, "[T0] result frame=");
        Append(line, ref length, feed.ShownSeq);
        Append(line, ref length, " class=");
        Append(line, ref length, FrameRing.ClassOf(feed.ShownValue));
        Append(line, ref length, " score=");
        Append(line, ref length, FrameRing.ScoreOf(feed.ShownValue));
        Append(line, ref length, " latency_us=");
        Append(line, ref length, feed.ShownLatency / 1000);
        Append(line, ref length, "\n");
        Runtime.Write(line.Slice(0, length));
    }

    // ASCII text; what doesn't fit is cut
    static void Append(Span<byte> line, ref int length, string text)
    {
        for (int i = 0; i < text.Length && length < line.Length; i++)
        {
            line[length++] = (byte)text[i];
        }
    }

    static void Append(Span<byte> line, ref int length, long value)
    {
        Span<byte> digits = stackalloc byte[20];
        ulong magnitude = value < 0 ? (ulong)(-(value + 1)) + 1 : (ulong)value;
        int count = 0;
        do
        {
            digits[count++] = (byte)('0' + (int)(magnitude % 10));
            magnitude /= 10;
        }
        while (magnitude != 0);

        if (value < 0 && length < line.Length)
        {
            line[length++] = (byte)'-';
        }

        while (count > 0 && length < line.Length)
        {
            line[length++] = digits[--count];
        }
    }

    // a hello passed: connect to (its pid, its chid); on failure the old connection stays
    [Allocates]
    static void Reconnect(ref Feed feed)
    {
        int coid = Pulses.Connect(feed.PendingPid, feed.PendingChid);
        Runtime.Write("[T0] hello pid=");
        Runtime.Write(feed.PendingPid);
        Runtime.Write(" chid=");
        Runtime.Write(feed.PendingChid);
        if (coid < 0)
        {
            rejects[(int)Reject.Connect]++;
            Runtime.Write(" connect failed, errno ");
            Runtime.Write(-coid);
            Runtime.WriteLine("");
            return;
        }

        if (feed.Coid >= 0)
        {
            Pulses.Disconnect(feed.Coid);
            feed.Replacements++;
        }

        feed.Connects++;
        feed.Coid = coid;
        feed.HelloScoid = feed.PendingScoid;
        feed.CreditBusy = false;
        Runtime.WriteLine(" connected");
    }

    [Allocates]
    static void Detach(ref Feed feed)
    {
        if (feed.Coid >= 0)
        {
            Pulses.Disconnect(feed.Coid);
        }

        feed.Coid = -1;
        feed.HelloScoid = -1;
        feed.CreditBusy = false;
    }

    // the header, then a barrier, then magic: a reader that sees magic sees the rest
    static void WriteHeader(in SharedMemory memory, int pid, int chid)
    {
        memory.WriteUInt32(FrameRing.VersionOffset, FrameRing.Version);
        memory.WriteUInt32(FrameRing.SlotsOffset, FrameRing.Slots);
        memory.WriteUInt32(FrameRing.SlotSizeOffset, FrameRing.SlotSize);
        memory.WriteUInt32(FrameRing.WidthOffset, FrameRing.Side);
        memory.WriteUInt32(FrameRing.HeightOffset, FrameRing.Side);
        memory.WriteUInt32(FrameRing.FormatOffset, FrameRing.FormatRgb24);
        memory.WriteUInt32(FrameRing.WriterPidOffset, (uint)pid);
        memory.WriteUInt32(FrameRing.ResultChidOffset, (uint)chid);
        long nonce = Clock.MonotonicNanoseconds;
        memory.WriteUInt32(FrameRing.NonceOffset, (uint)nonce);
        memory.WriteUInt32(FrameRing.NonceOffset + 4, (uint)(nonce >> 32));
        SharedMemory.Barrier();
        memory.WriteUInt32(FrameRing.MagicOffset, FrameRing.Magic);
    }

    static void Record(ref Histogram histogram, long ns, ref long max)
    {
        long bucket = ns < 0 ? 0 : ns / BucketNs;
        histogram[bucket < Buckets ? (int)bucket : Buckets]++;
        max = Math.Max(max, ns);
    }

    // the bucket holding the q-th permille sample, as its upper edge in us (the max for the overflow bucket)
    static long Percentile(in Histogram histogram, int permille, long max)
    {
        long total = 0;
        for (int i = 0; i <= Buckets; i++)
        {
            total += histogram[i];
        }

        long rank = (total * permille + 999) / 1000, seen = 0;
        for (int i = 0; i < Buckets; i++)
        {
            seen += histogram[i];
            if (seen >= rank && rank > 0)
            {
                return Math.Min((i + 1) * BucketNs, max) / 1000;
            }
        }

        return max / 1000;
    }

    static void Summary(in Feed feed, in UvcStats stats)
    {
        long span = feed.Last - feed.First;
        Runtime.Write("[T0] summary");
        Field("frames", feed.Frames);
        Field("fps_milli", span > 0 ? (feed.Frames - 1) * 1000L * Second / span : 0);
        Field("dropped", feed.Dropped);
        Field("overruns", (long)stats.Overruns);
        Field("bus_losses", (long)stats.BusLosses);
        Runtime.WriteLine("");
        Times("age_us", ages, feed.MaxAge);
        Times("publish_us", publishes, feed.MaxPublish);
        Runtime.Write("[T0] results");
        Field("accepted", feed.Accepted);
        Field("range", rejects[(int)Reject.Range]);
        Field("window", rejects[(int)Reject.Window]);
        Field("sender", rejects[(int)Reject.Sender]);
        Field("rate", rejects[(int)Reject.Rate]);
        Field("connect", rejects[(int)Reject.Connect]);
        Field("kernel", rejects[(int)Reject.Kernel]);
        Field("code", rejects[(int)Reject.Code]);
        Field("flood", rejects[(int)Reject.Flood]);
        Runtime.WriteLine("");
        Runtime.Write("[T0] link");
        Field("backlog", feed.Backlog);
        Field("credit_timeouts", feed.CreditTimeouts);
        Field("connects", feed.Connects);
        Field("replacements", feed.Replacements);
        Field("disconnects", feed.Disconnects);
        Field("send_errors", feed.SendErrors);
        Field("receive_errors", feed.ReceiveErrors);
        Field("reconnect_us_max", feed.MaxReconnect / 1000);
        Runtime.WriteLine("");
        // tracking, or stopped by the HAT failing
        if (feed.Tracking || feed.ServoErrors > 0)
        {
            Times("track_us", tracks, feed.MaxTrack);
            Runtime.Write("[T0] track");
            Field("seen", feed.Seen);
            Field("moves", feed.Moves);
            Field("servo_errors", feed.ServoErrors);
            Field("stopped_by_signal", feed.Signalled ? 1 : 0);
            Runtime.WriteLine("");
        }
    }

    static void Times(string name, in Histogram histogram, long max)
    {
        Runtime.Write("[T0] ");
        Runtime.Write(name);
        Field("p50", Percentile(histogram, 500, max));
        Field("p99", Percentile(histogram, 990, max));
        Field("max", max / 1000);
        Runtime.WriteLine("");
    }

    static void Field(string name, long value)
    {
        Runtime.Write(" ");
        Runtime.Write(name);
        Runtime.Write("=");
        Runtime.Write(value);
    }

    // fails fast on a start-up errno: prints it, and exits with StartFailed
    static void Require(int error, string what)
    {
        if (error != 0)
        {
            Runtime.Write("CameraFeed: ");
            Runtime.Write(what);
            Runtime.Write(" failed, errno ");
            Runtime.Write(error);
            Runtime.WriteLine("");
            Runtime.Fail(StartFailed, "CameraFeed: start-up failed");
        }
    }

    static bool ParseArguments(ref int count, ref int priority, ref bool tracking, ref int red)
    {
        bool redGiven = false;
        for (int i = 1; i < Runtime.ArgumentCount; i++)
        {
            var text = Runtime.Argument(i);
            if (Is(text, "--priority") && i + 1 < Runtime.ArgumentCount)
            {
                if (!Parse(Runtime.Argument(++i), out priority) || priority < 1 || priority > 63)
                {
                    return false;
                }
            }
            else if (Is(text, "--red") && i + 1 < Runtime.ArgumentCount)
            {
                if (!Parse(Runtime.Argument(++i), out red) || red < 1 || red > 127)
                {
                    return false;
                }

                redGiven = true;
            }
            else if (Is(text, "--track"))
            {
                tracking = true;
            }
            else if (!Parse(text, out count) || count < 1)
            {
                return false;
            }
        }

        // --red means nothing without --track
        return tracking || !redGiven;
    }

    static bool Is(ReadOnlySpan<byte> text, string option)
    {
        if (text.Length != option.Length)
        {
            return false;
        }

        for (int i = 0; i < option.Length; i++)
        {
            if (text[i] != option[i])
            {
                return false;
            }
        }

        return true;
    }

    static bool Parse(ReadOnlySpan<byte> text, out int value)
    {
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
