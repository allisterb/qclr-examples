// The PiCar-X's ultrasonic distance sensor (an HC-SR04-style module on the Robot HAT V4's D2 and D3) on a Raspberry
// Pi 4 under QNX. A Tier 0 program: no heap, no GC, no exceptions; the GPIO registers mapped directly.
//
//   Ultrasonic [count]    take count readings (1-100, default 20), ten a second
//
// A reading: a 10 µs pulse on trigger (GPIO 27, the HAT's D2), after which the sensor holds echo (GPIO 22, D3) high for
// the sound's round trip, about 58 µs per centimetre. The echo is timed by polling the level register against the CPU
// cycle counter (54 MHz on the Pi 4, 18.5 ns a cycle) at FIFO priority 50, so a reading is only as coarse as the gap
// between two polls, printed with each reading. Needs root (the GPIO mapping, the priority). GPIO 22 and 27's function
// and pull are put back on exit; SIGHUP, SIGINT, SIGQUIT, SIGPIPE and SIGTERM are held until then, so a stop request
// waits for the run to finish (at most about 10 s). SIGKILL can't be held: it leaves trigger an output, driven low.
using System;
using QClr.Rt;
using QClr.Rt.Qnx;
using QClrExamples.Ultrasonic;

static class Program
{
    // maps and unmaps the GPIO block (Setup, Teardown): allocation is start-up and shutdown only (QCLR2010)
    // SAFETY: pointers only to the two signal-mask locals, which sigprocmask reads and writes as one 64-bit sigset_t.
    [Allocates]
    static unsafe int Main()
    {
        uint count = DefaultCount;
        if (Runtime.ArgumentCount > 2 || (Runtime.ArgumentCount == 2
            && (!ParseDecimal(Runtime.Argument(1), out count) || count < 1 || count > MaxCount)))
        {
            Runtime.WriteLine("usage: Ultrasonic [count 1-100]");
            return ExitUsage;
        }

        // Held, not lost: one that arrives while the pins are changed ends the process once they're put back.
        // SIGPIPE too: a closed output pipe then fails the write (EPIPE) instead of killing the process mid-run
        ulong held = 1UL << (Libc.SIGHUP - 1) | 1UL << (Libc.SIGINT - 1) | 1UL << (SIGQUIT - 1) | 1UL << (SIGPIPE - 1)
            | 1UL << (Libc.SIGTERM - 1), previous;
        if (Libc.SignalMask(Libc.SigBlock, &held, &previous) != 0)
        {
            return Report("blocking signals failed", Libc.Errno(), ExitSetup);
        }

        int status = Setup();
        if (status == 0)
        {
            status = Run((int)count);
        }

        Teardown();
        Libc.SignalMask(Libc.SigSetMask, &previous, null);
        return status;
    }

    // Maps the GPIO block, makes trigger an output (low) and echo an input with pull-down, and raises the priority.
    [Allocates]
    private static int Setup()
    {
        int error = gpio.Open();
        if (error != 0)
        {
            return Report("mapping the GPIO registers failed (root needed)", error, ExitSetup);
        }

        gpioOpen = true;
        triggerFunction = gpio.GetFunction(Trigger);
        triggerPull = gpio.GetPull(Trigger);
        echoFunction = gpio.GetFunction(Echo);
        echoPull = gpio.GetPull(Echo);

        // the output latch is set low before the pin becomes an output, so there's no stray pulse
        gpio.SetLow(Trigger);
        gpio.SetFunction(Trigger, Gpio.Output);
        gpio.SetPull(Echo, Gpio.PullDown);
        gpio.SetFunction(Echo, Gpio.Input);

        error = Scheduling.Set(SchedulingPolicy.Fifo, Priority);
        if (error != 0)
        {
            return Report("setting FIFO priority 50 failed", error, ExitSetup);
        }

        cyclesPerSecond = Clock.CyclesPerSecond;
        Runtime.Write("cycle counter ");
        Runtime.Write((long)(cyclesPerSecond / 1000));
        Runtime.Write(" kHz, FIFO priority ");
        Runtime.Write(Scheduling.CurrentPriority);
        Runtime.Write("\n");
        return 0;
    }

    private static int Run(int count)
    {
        Span<long> distances = stackalloc long[MaxCount];
        int valid = 0;
        ulong worstGap = 0;
        long next = Clock.MonotonicNanoseconds;
        for (int i = 1; i <= count; i++)
        {
            int result = Measure(out ulong echo, out ulong gap);
            Runtime.Write(i);
            if (result == Ok)
            {
                long echoNanoseconds = Nanoseconds(echo);
                long millimetres = echoNanoseconds * SpeedOfSoundMetresPerSecond / 2000000;
                distances[valid++] = millimetres;
                worstGap = gap > worstGap ? gap : worstGap;
                Runtime.Write(": echo ");
                Runtime.Write(echoNanoseconds / 1000);
                Runtime.Write(" us, ");
                WriteCentimetres(millimetres);
                Runtime.Write(" (poll gap ");
                Runtime.Write(Nanoseconds(gap));
                Runtime.Write(" ns)\n");
            }
            else
            {
                Runtime.WriteLine(result == NoEcho ? ": no echo (sensor connected?)"
                    : result == OutOfRange ? ": out of range (over 5 m, or nothing in front)"
                    : ": echo still high from the last reading");
            }

            // the sensor needs about 60 ms between triggers: without the sleep, readings would run back to back
            next += PeriodNanoseconds;
            int error = Clock.SleepUntil(next);
            if (error != 0)
            {
                return Report("the period's sleep failed", error, ExitSetup);
            }
        }

        if (valid == 0)
        {
            Runtime.WriteLine("no readings");
            return ExitNoReadings;
        }

        Sort(distances.Slice(0, valid));
        Runtime.Write(valid);
        Runtime.Write(" of ");
        Runtime.Write(count);
        Runtime.Write(" readings: median ");
        WriteCentimetres(distances[valid / 2]);
        Runtime.Write(", min ");
        WriteCentimetres(distances[0]);
        Runtime.Write(", max ");
        WriteCentimetres(distances[valid - 1]);
        Runtime.Write(", worst poll gap ");
        Runtime.Write(Nanoseconds(worstGap));
        Runtime.Write(" ns\n");
        return 0;
    }

    // One reading: Ok with the echo's length and the longest gap between two polls around either edge or while it was high (both in
    // cycles), or NoEcho, OutOfRange or EchoStuck. Busy-waits: at most EchoMaxMicroseconds twice and RiseTimeout once.
    private static int Measure(out ulong echoCycles, out ulong worstGap)
    {
        echoCycles = 0;
        worstGap = 0;

        // a sensor that saw nothing may still hold the last echo high
        ulong deadline = Clock.Cycles + Cycles(EchoMaxMicroseconds);
        while (gpio.IsHigh(Echo))
        {
            if (Clock.Cycles > deadline)
            {
                return EchoStuck;
            }
        }

        gpio.SetHigh(Trigger);
        ulong pulseEnd = Clock.Cycles + Cycles(TriggerMicroseconds);
        while (Clock.Cycles < pulseEnd)
        {
        }

        gpio.SetLow(Trigger);

        // each edge is known only to within the gap between the poll before it and the one that saw it, so both
        // edges' gaps go into worstGap
        deadline = Clock.Cycles + Cycles(RiseTimeoutMicroseconds);
        ulong rise, lastLow = Clock.Cycles;
        while (true)
        {
            rise = Clock.Cycles;
            if (gpio.IsHigh(Echo))
            {
                worstGap = rise - lastLow;
                break;
            }

            lastLow = rise;
            if (rise > deadline)
            {
                return NoEcho;
            }
        }

        deadline = rise + Cycles(EchoMaxMicroseconds);
        ulong last = rise, now;
        while (true)
        {
            now = Clock.Cycles;
            worstGap = now - last > worstGap ? now - last : worstGap;
            last = now;
            if (!gpio.IsHigh(Echo))
            {
                break;
            }

            if (now > deadline)
            {
                return OutOfRange;
            }
        }

        echoCycles = now - rise;
        return Ok;
    }

    // Puts GPIO 22 and 27 back as they were (trigger left low) and unmaps the block.
    [Allocates]
    private static void Teardown()
    {
        if (!gpioOpen)
        {
            return;
        }

        gpio.SetLow(Trigger);
        gpio.SetFunction(Trigger, triggerFunction);
        gpio.SetPull(Trigger, triggerPull);
        gpio.SetFunction(Echo, echoFunction);
        gpio.SetPull(Echo, echoPull);
        gpio.Close();
    }

    private static ulong Cycles(long microseconds) => (ulong)microseconds * cyclesPerSecond / 1000000;

    private static long Nanoseconds(ulong cycles) => (long)(cycles * 1000000000 / cyclesPerSecond);

    // millimetres as centimetres with one decimal
    private static void WriteCentimetres(long millimetres)
    {
        Runtime.Write(millimetres / 10);
        Runtime.Write(".");
        Runtime.Write(millimetres % 10);
        Runtime.Write(" cm");
    }

    private static void Sort(Span<long> values)
    {
        for (int i = 1; i < values.Length; i++)
        {
            long value = values[i];
            int j = i - 1;
            for (; j >= 0 && values[j] > value; j--)
            {
                values[j + 1] = values[j];
            }

            values[j + 1] = value;
        }
    }

    private static int Report(string what, int error, int exitCode)
    {
        Runtime.Write(what);
        Runtime.Write(" (errno ");
        Runtime.Write(error);
        Runtime.Write(")\n");
        return exitCode;
    }

    // Decimal, at most 3 digits.
    private static bool ParseDecimal(ReadOnlySpan<byte> text, out uint value)
    {
        value = 0;
        if (text.Length == 0 || text.Length > 3)
        {
            return false;
        }

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] < '0' || text[i] > '9')
            {
                return false;
            }

            value = value * 10 + (uint)(text[i] - '0');
        }

        return true;
    }

    // QNX signal numbers QClr.Rt's Libc doesn't name
    private const int SIGQUIT = 3;
    private const int SIGPIPE = 13;

    private const int ExitUsage = 1;
    private const int ExitSetup = 2;
    private const int ExitNoReadings = 3;

    private const int Ok = 0;
    private const int NoEcho = 1;
    private const int OutOfRange = 2;
    private const int EchoStuck = 3;

    // BCM numbers: the Robot HAT V4's D2 (trigger) and D3 (echo)
    private const int Trigger = 27;
    private const int Echo = 22;

    private const int Priority = 50;
    private const uint DefaultCount = 20;
    private const int MaxCount = 100;
    private const long PeriodNanoseconds = 100000000;
    private const long TriggerMicroseconds = 10;
    // the sensor starts its echo a few hundred µs after the trigger
    private const long RiseTimeoutMicroseconds = 10000;
    // about 5 m; a sensor that hears nothing holds echo high for about 38 ms
    private const long EchoMaxMicroseconds = 30000;
    private const long SpeedOfSoundMetresPerSecond = 343;

    private static Gpio gpio;
    private static bool gpioOpen;
    private static uint triggerFunction, triggerPull, echoFunction, echoPull;
    private static ulong cyclesPerSecond;
}
