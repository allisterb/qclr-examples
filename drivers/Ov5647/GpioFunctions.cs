using QClr.Rt;
using QClr.Rt.Qnx;

namespace QClrExamples.Ov5647
{
    /// <summary>
    /// The BCM2711's GPIO function-select registers (GPFSEL0-5, three bits per pin), mapped directly. Only the
    /// function is touched: pulls and levels stay as they are. A set is a read-modify-write of a register shared by
    /// ten pins, so another process changing a neighbouring pin at the same moment could lose its change.
    /// </summary>
    // SAFETY: registers is the 0x100-byte mapping of GPFSEL0-5 and the rest of the GPIO block, made uncached by Open;
    // Register fails fast for an unmapped block or a pin outside 0-57, so every access is within GPFSEL0-5. Accesses go
    // through Libc.Read32/Write32 (volatile), never plain dereferences.
    internal unsafe struct GpioFunctions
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

        /// <summary>Pin <paramref name="pin"/>'s function (0-57): <see cref="Input"/>, <see cref="Alt0"/>, ...</summary>
        public uint Get(int pin) => (Libc.Read32(Register(pin)) >> (pin % 10 * 3)) & 7;

        public void Set(int pin, uint function)
        {
            int shift = pin % 10 * 3;
            uint* register = Register(pin);
            Libc.Write32(register, (Libc.Read32(register) & ~(7u << shift)) | ((function & 7) << shift));
        }

        [Allocates]
        public void Close()
        {
            if (registers != null)
            {
                Libc.UnmapDeviceMemory(registers, Span);
                registers = null;
            }
        }

        // GPFSEL(pin / 10); fails fast (exit 70, EX_SOFTWARE) before Open or for a pin the BCM2711 doesn't have
        private uint* Register(int pin)
        {
            if (registers == null || (uint)pin > MaxPin)
            {
                Runtime.Fail(70, "GpioFunctions: not open, or a pin outside 0-57");
            }

            return registers + pin / 10;
        }

        #endregion

        #region Fields

        public const uint Input = 0;
        public const uint Alt0 = 4;
        public const uint Alt1 = 5;

        private const ulong Physical = 0xfe200000;
        private const nuint Span = 0x100;
        private const uint MaxPin = 57;

        private uint* registers;

        #endregion
    }
}
