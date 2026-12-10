// OV5647 camera sensor on a Raspberry Pi 4 under QNX, step 1: power, I2C, chip ID, reset and register access.
// A Tier 0 program: no heap, no GC, no exceptions; hardware through libc (mmap_device_memory, devctl).
//
//   Ov5647                    probe: power on, wait for the sensor, chip ID and revision, software reset, ID again
//   Ov5647 read <reg> [n]     read n registers (default 1) from <reg>, e.g. read 0x300a 2
//   Ov5647 write <reg> <val>  write one register and read it back (lost at the power-off that follows)
//
// Needs root and the bus-0 I2C driver: i2c-bcm2711 -p0xfe205000 --b100000 --u0 (/dev/i2c0). The camera connector's
// I2C is BSC0 on GPIO 44/45 (alt1); GPIO 0/1 are BSC0 too (alt0) and are made inputs while the program runs. Every
// change (Power Enable, pin functions) is put back on exit; SIGINT, SIGTERM and SIGHUP are held until then. If the
// camera was already powered, something else may be using it: the probe then skips the reset and write is refused.
using System;
using QClr.Rt;
using QClr.Rt.Qnx;
using QClrExamples.Ov5647;

static class Program
{
    // maps and unmaps the hardware (Setup, Teardown): allocation is start-up and shutdown only (QCLR2010)
    // SAFETY: pointers only to the two signal-mask locals, which sigprocmask reads and writes as one 64-bit sigset_t.
    [Allocates]
    static unsafe int Main()
    {
        int command = Runtime.ArgumentCount > 1 ? ParseCommand(Runtime.Argument(1)) : Probe;
        uint register = 0, value = 1;
        bool valid = command switch
        {
            Probe => Runtime.ArgumentCount == 1 || Runtime.ArgumentCount == 2,
            Read => Runtime.ArgumentCount is 3 or 4 && ParseNumber(Runtime.Argument(2), out register) && register <= 0xFFFF
                && (Runtime.ArgumentCount == 3 || (ParseNumber(Runtime.Argument(3), out value) && value >= 1 && value <= 64))
                && register + value <= 0x10000,
            Write => Runtime.ArgumentCount == 4 && ParseNumber(Runtime.Argument(2), out register) && register <= 0xFFFF
                && ParseNumber(Runtime.Argument(3), out value) && value <= 0xFF,
            _ => false,
        };

        if (!valid)
        {
            Runtime.WriteLine("usage: Ov5647 [probe | read <reg> [count 1-64] | write <reg> <value>]");
            return ExitUsage;
        }

        // Held, not lost: one that arrives while the hardware is changed ends the process once it's put back.
        ulong held = 1UL << (Libc.SIGHUP - 1) | 1UL << (Libc.SIGINT - 1) | 1UL << (Libc.SIGTERM - 1), previous;
        if (Libc.SignalMask(Libc.SigBlock, &held, &previous) != 0)
        {
            return Report("blocking signals failed", Libc.Errno(), ExitSetup);
        }

        int status = Setup();
        if (status == 0)
        {
            status = command switch
            {
                Read => RunRead((ushort)register, (int)value),
                Write => RunWrite((ushort)register, (byte)value),
                _ => RunProbe(),
            };
        }

        int restored = Teardown();
        Libc.SignalMask(Libc.SigSetMask, &previous, null);
        // hardware left changed matters more than why the run failed
        return restored != 0 ? restored : status;
    }

    // Maps the hardware, frees BSC0's second pin pair, opens the bus and powers the camera; waits for the sensor.
    [Allocates]
    private static int Setup()
    {
        int error = gpio.Open();
        if (error != 0)
        {
            return Report("mapping the GPIO registers failed (root needed)", error, ExitSetup);
        }

        gpioOpen = true;
        for (int i = 0; i < PinCount; i++)
        {
            savedFunctions |= gpio.Get(Pin(i)) << (i * 8);
        }

        if (gpio.Get(44) != GpioFunctions.Alt1 || gpio.Get(45) != GpioFunctions.Alt1)
        {
            Runtime.WriteLine("GPIO 44/45 weren't SDA0/SCL0 (alt1): setting them");
            gpio.Set(44, GpioFunctions.Alt1);
            gpio.Set(45, GpioFunctions.Alt1);
        }

        gpio.Set(0, GpioFunctions.Input);
        gpio.Set(1, GpioFunctions.Input);

        error = mailbox.Open();
        if (error != 0)
        {
            return Report("opening the firmware mailbox failed", error, ExitSetup);
        }

        error = bus.Open("/dev/i2c0");
        if (error != 0)
        {
            return Report(error == Libc.ENOENT
                ? "no /dev/i2c0: start i2c-bcm2711 -p0xfe205000 --b100000 --u0 first"
                : "opening /dev/i2c0 failed", error, ExitSetup);
        }

        error = mailbox.GetGpio(PowerEnable, out powerBefore);
        if (error == 0)
        {
            // before the set: a set reported as failed may still have happened, and Teardown must undo it
            powerChanged = powerBefore != 1;
            error = mailbox.SetGpio(PowerEnable, 1);
        }

        if (error != 0)
        {
            return Report("setting the camera's Power Enable through the firmware failed", error, ExitSetup);
        }

        error = mailbox.GetGpio(PowerEnable, out uint powerNow);
        Runtime.Write("Power Enable (firmware GPIO 133): ");
        Runtime.Write(powerBefore);
        Runtime.Write(" -> ");
        Runtime.Write(error == 0 ? powerNow : -1);
        Runtime.Write("\n");
        if (error != 0 || powerNow != 1)
        {
            return Report("Power Enable didn't read back high", error, ExitSetup);
        }

        error = Ov5647Sensor.WaitUntilReady(ref bus, ReadyTimeoutNanoseconds, out long elapsed);
        if (error != 0)
        {
            return Report("the sensor never answered at 0x36 (cable seated? contacts facing the right way?)", error, ExitNoSensor);
        }

        Runtime.Write("sensor answered at 0x36 after ");
        Runtime.Write(elapsed / 1000);
        Runtime.Write(" us\n");
        return 0;
    }

    private static int RunProbe()
    {
        int status = CheckChipId();
        if (status != 0)
        {
            return status;
        }

        Span<byte> revision = stackalloc byte[1];
        int error = Ov5647Sensor.Read(ref bus, Ov5647Sensor.Revision, revision);
        if (error != 0)
        {
            return Report("reading the revision failed", error, ExitI2c);
        }

        Runtime.Write("revision (0x302A): ");
        WriteHex(revision[0], 2);
        Runtime.Write("\n");

        if (!powerChanged)
        {
            Runtime.WriteLine("the camera was already powered (in use?): software reset skipped");
            return 0;
        }

        error = Ov5647Sensor.Reset(ref bus);
        if (error != 0)
        {
            return Report("software reset failed", error, ExitI2c);
        }

        Runtime.WriteLine("software reset done");
        return CheckChipId();
    }

    private static int RunRead(ushort register, int count)
    {
        Span<byte> values = stackalloc byte[64];
        values = values.Slice(0, count);
        int error = Ov5647Sensor.Read(ref bus, register, values);
        if (error != 0)
        {
            return Report("register read failed", error, ExitI2c);
        }

        for (int i = 0; i < count; i++)
        {
            WriteHex((uint)(register + i), 4);
            Runtime.Write(": ");
            WriteHex(values[i], 2);
            Runtime.Write("\n");
        }

        return 0;
    }

    private static int RunWrite(ushort register, byte value)
    {
        if (!powerChanged)
        {
            Runtime.WriteLine("the camera was already powered (in use?): not writing to it");
            return ExitInUse;
        }

        int error = Ov5647Sensor.Write(ref bus, register, value);
        if (error != 0)
        {
            return Report("register write failed", error, ExitI2c);
        }

        return RunRead(register, 1);
    }

    private static int CheckChipId()
    {
        int error = Ov5647Sensor.ReadChipId(ref bus, out ushort id);
        if (error != 0)
        {
            return Report("reading the chip ID failed", error, ExitI2c);
        }

        Runtime.Write("chip ID (0x300A): ");
        WriteHex(id, 4);
        if (id != Ov5647Sensor.ExpectedChipId)
        {
            Runtime.Write(", not an OV5647 (5647)\n");
            return ExitWrongChip;
        }

        Runtime.Write(", OV5647\n");
        return 0;
    }

    // Puts back whatever Setup changed, in reverse: 0, or ExitRestore if Power Enable couldn't be.
    [Allocates]
    private static int Teardown()
    {
        int status = 0;
        if (powerChanged)
        {
            int error = mailbox.SetGpio(PowerEnable, powerBefore);
            if (error != 0)
            {
                status = Report("restoring Power Enable failed: the camera may still be powered", error, ExitRestore);
            }
        }

        bus.Close();
        mailbox.Close();
        if (gpioOpen)
        {
            for (int i = 0; i < PinCount; i++)
            {
                gpio.Set(Pin(i), (savedFunctions >> (i * 8)) & 0xFF);
            }

            gpio.Close();
        }

        return status;
    }

    private static int Report(string what, int error, int exitCode)
    {
        Runtime.Write(what);
        Runtime.Write(" (errno ");
        Runtime.Write(error);
        Runtime.Write(")\n");
        return exitCode;
    }

    private static int ParseCommand(ReadOnlySpan<byte> word) =>
        Is(word, "probe") ? Probe : Is(word, "read") ? Read : Is(word, "write") ? Write : -1;

    private static bool Is(ReadOnlySpan<byte> word, string text)
    {
        if (word.Length != text.Length)
        {
            return false;
        }

        for (int i = 0; i < word.Length; i++)
        {
            if (word[i] != text[i])
            {
                return false;
            }
        }

        return true;
    }

    // Decimal, or hexadecimal with 0x. At most 8 digits.
    private static bool ParseNumber(ReadOnlySpan<byte> text, out uint value)
    {
        value = 0;
        bool hex = text.Length > 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X');
        int start = hex ? 2 : 0;
        if (text.Length == start || text.Length - start > 8)
        {
            return false;
        }

        for (int i = start; i < text.Length; i++)
        {
            int c = text[i];
            int digit = c >= '0' && c <= '9' ? c - '0'
                : hex && c >= 'a' && c <= 'f' ? c - 'a' + 10
                : hex && c >= 'A' && c <= 'F' ? c - 'A' + 10
                : -1;
            if (digit < 0)
            {
                return false;
            }

            value = value * (hex ? 16u : 10u) + (uint)digit;
        }

        return true;
    }

    private static void WriteHex(uint value, int digits)
    {
        Span<byte> text = stackalloc byte[8];
        for (int i = digits - 1; i >= 0; i--)
        {
            int nibble = (int)(value & 0xF);
            text[i] = (byte)(nibble < 10 ? '0' + nibble : 'a' + nibble - 10);
            value >>= 4;
        }

        Runtime.Write(text.Slice(0, digits));
    }

    private const int Probe = 0;
    private const int Read = 1;
    private const int Write = 2;

    private const int ExitUsage = 1;
    private const int ExitSetup = 2;
    private const int ExitNoSensor = 3;
    private const int ExitWrongChip = 4;
    private const int ExitI2c = 5;
    private const int ExitRestore = 6;
    private const int ExitInUse = 7;

    // Firmware GPIO 128 + 5: the expander line wired to the camera connector's CAM_IO0 (Power Enable) on the Pi 4.
    private const uint PowerEnable = 133;
    private const long ReadyTimeoutNanoseconds = 200000000;

    // Pins whose function Setup may change, restored by Teardown; their saved functions, 8 bits each.
    private const int PinCount = 4;

    private static int Pin(int index) => index switch { 0 => 0, 1 => 1, 2 => 44, _ => 45 };

    private static GpioFunctions gpio;
    private static FirmwareMailbox mailbox;
    private static I2cBus bus;
    private static bool gpioOpen;
    private static uint powerBefore;
    private static bool powerChanged;
    private static uint savedFunctions;
}
