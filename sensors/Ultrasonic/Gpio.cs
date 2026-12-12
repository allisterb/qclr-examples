using QClr.Rt;
using QClr.Rt.Qnx;

namespace QClrExamples.Ultrasonic
{
    /// <summary>
    /// The BCM2711's GPIO block, mapped directly, for pins 0-31 (bank 0): function select, set, clear, level and pulls.
    /// Set and clear write single-bit registers, so they can't disturb other pins; function and pull changes are a
    /// read-modify-write of a register shared with other pins, so another process changing a neighbouring pin at the
    /// same moment could lose its change.
    /// </summary>
    // SAFETY: registers is the 0x100-byte mapping of the GPIO block made uncached by Open. Every access goes through
    // Word, which fails fast before Open or for a pin outside 0-31, so the offsets used (GPFSEL0-3, GPSET0, GPCLR0,
    // GPLEV0, GPIO_PUP_PDN_CNTRL_REG0-1) are all inside the mapping. Accesses go through Libc.Read32/Write32
    // (volatile), never plain dereferences.
    internal unsafe struct Gpio
    {
        #region Methods

        /// <summary>Maps the GPIO block. Errno.</summary>
        [Allocates]
        public int Open()
        {
            void* mapped = Libc.MapDeviceMemory(null, Span, Libc.ProtRead | Libc.ProtWrite | Libc.ProtNoCache, 0, Physical);
            if ((nint)mapped == Libc.MapFailed)
            {
                return Libc.Errno();
            }

            registers = (uint*)mapped;
            return 0;
        }

        /// <summary>Pin <paramref name="pin"/>'s function: <see cref="Input"/>, <see cref="Output"/> or an alternate.</summary>
        public uint GetFunction(int pin) => (Libc.Read32(Word(FunctionSelect + pin / 10, pin)) >> (pin % 10 * 3)) & 7;

        public void SetFunction(int pin, uint function)
        {
            int shift = pin % 10 * 3;
            uint* word = Word(FunctionSelect + pin / 10, pin);
            Libc.Write32(word, (Libc.Read32(word) & ~(7u << shift)) | ((function & 7) << shift));
        }

        /// <summary>Pin <paramref name="pin"/>'s pull: <see cref="PullNone"/>, <see cref="PullUp"/> or <see cref="PullDown"/>.</summary>
        public uint GetPull(int pin) => (Libc.Read32(Word(PullControl + pin / 16, pin)) >> (pin % 16 * 2)) & 3;

        public void SetPull(int pin, uint pull)
        {
            int shift = pin % 16 * 2;
            uint* word = Word(PullControl + pin / 16, pin);
            Libc.Write32(word, (Libc.Read32(word) & ~(3u << shift)) | ((pull & 3) << shift));
        }

        /// <summary>Drives an output pin high.</summary>
        public void SetHigh(int pin) => Libc.Write32(Word(SetRegister, pin), 1u << pin);

        /// <summary>Drives an output pin low.</summary>
        public void SetLow(int pin) => Libc.Write32(Word(ClearRegister, pin), 1u << pin);

        /// <summary>The pin's level, read from GPLEV0: a few tens of nanoseconds.</summary>
        public bool IsHigh(int pin) => (Libc.Read32(Word(LevelRegister, pin)) & (1u << pin)) != 0;

        [Allocates]
        public void Close()
        {
            if (registers != null)
            {
                Libc.UnmapDeviceMemory(registers, Span);
                registers = null;
            }
        }

        // The register at word offset index; fails fast (exit 70, EX_SOFTWARE) before Open or for a pin outside 0-31
        private uint* Word(int index, int pin)
        {
            if (registers == null || (uint)pin > MaxPin)
            {
                Runtime.Fail(70, "Gpio: not open, or a pin outside 0-31");
            }

            return registers + index;
        }

        #endregion

        #region Fields

        public const uint Input = 0;
        public const uint Output = 1;
        public const uint PullNone = 0;
        public const uint PullUp = 1;
        public const uint PullDown = 2;

        // word offsets in the GPIO block (BCM2711 peripherals, section 5.2)
        private const int FunctionSelect = 0x00 / 4;   // GPFSEL0-5
        private const int SetRegister = 0x1C / 4;      // GPSET0
        private const int ClearRegister = 0x28 / 4;    // GPCLR0
        private const int LevelRegister = 0x34 / 4;    // GPLEV0
        private const int PullControl = 0xE4 / 4;      // GPIO_PUP_PDN_CNTRL_REG0-3

        private const ulong Physical = 0xfe200000;
        private const nuint Span = 0x100;
        private const uint MaxPin = 31;

        private uint* registers;

        #endregion
    }
}
