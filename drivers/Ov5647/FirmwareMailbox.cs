using QClr.Rt;
using QClr.Rt.Qnx;

namespace QClrExamples.Ov5647
{
    /// <summary>
    /// The Raspberry Pi 4 firmware's property mailbox (VideoCore, channel 8), used here to get and set the firmware's
    /// GPIOs, the expander lines included (128 + n). The camera's Power Enable (CAM_IO0) is expander line 5, which only
    /// the firmware can drive. The message buffer is uncached memory below 1 GB, which the VideoCore sees at
    /// phys | 0xC0000000.
    /// </summary>
    // SAFETY: registers maps the mailbox's 0x40 bytes, and every offset used is a constant below 0x40; buffer is a 4 KiB
    // uncached mapping of which words 0-7 are used. Call refuses to run unless both are mapped, and the reply is read
    // only after the firmware hands the buffer back (WaitForReply, then a barrier). Close keeps the buffer mapped while a
    // reply is owed, so the firmware never writes into memory that was given back. Register accesses go through
    // Libc.Read32/Write32 (volatile); the name buffer is a 32-byte stackalloc that CopyCString bounds.
    internal unsafe struct FirmwareMailbox
    {
        #region Methods

        /// <summary>Maps the mailbox and a message buffer. Errno.</summary>
        [Allocates]
        public int Open()
        {
            void* mapped = Libc.MapDeviceMemory(null, RegisterSpan, Libc.ProtRead | Libc.ProtWrite | Libc.ProtNoCache, 0, RegistersPhysical);
            if ((nint)mapped == Libc.MapFailed)
            {
                return Libc.Errno();
            }

            registers = (uint*)mapped;
            byte* name = stackalloc byte[32];
            Libc.CopyCString("/sysram&below1G", name, 32);
            memoryFd = Libc.TypedMemoryOpen(name, Libc.OpenReadWrite, Libc.TypedMemAllocateContiguous);
            if (memoryFd < 0)
            {
                return Libc.Errno();
            }

            hasMemoryFd = true;
            mapped = Libc.Map(null, BufferSize, Libc.ProtRead | Libc.ProtWrite | Libc.ProtNoCache, Libc.MapShared, memoryFd, 0);
            if ((nint)mapped == Libc.MapFailed)
            {
                return Libc.Errno();
            }

            buffer = (uint*)mapped;
            long physical;
            if (Libc.MemoryOffset(buffer, Libc.NoFd, BufferSize, &physical, null) != 0)
            {
                return Libc.Errno();
            }

            if (physical >= 0x40000000 || (physical & 0xF) != 0)
            {
                return Libc.EINVAL;
            }

            busAddress = (uint)physical | 0xC0000000u;
            return 0;
        }

        /// <summary>Reads firmware GPIO <paramref name="gpio"/>. Errno (EIO: the firmware refused, ETIMEDOUT: no reply).</summary>
        public int GetGpio(uint gpio, out uint state)
        {
            int error = Call(GetGpioState, gpio, 0);
            state = error == 0 ? buffer[6] : 0;
            return error;
        }

        /// <summary>Sets firmware GPIO <paramref name="gpio"/> to <paramref name="state"/> (0 or 1). Errno.</summary>
        public int SetGpio(uint gpio, uint state) => Call(SetGpioState, gpio, state);

        /// <summary>
        /// Unmaps everything. After a timed-out call the firmware may still write its reply into the buffer, so that
        /// reply is waited for first; if it never comes, the buffer stays mapped (freed when the process exits) rather
        /// than be handed back while the firmware may write to it.
        /// </summary>
        [Allocates]
        public void Close()
        {
            if (replyOwed && registers != null && WaitForReply(Clock.MonotonicNanoseconds + TimeoutNanoseconds))
            {
                replyOwed = false;
            }

            if (buffer != null && !replyOwed)
            {
                Libc.Unmap(buffer, BufferSize);
                buffer = null;
                if (hasMemoryFd)
                {
                    Libc.Close(memoryFd);
                    hasMemoryFd = false;
                }
            }

            if (registers != null)
            {
                Libc.UnmapDeviceMemory(registers, RegisterSpan);
                registers = null;
            }
        }

        // One tag per message: { size, request, tag, value size, request size, gpio, state, end }.
        private int Call(uint tag, uint gpio, uint state)
        {
            if (registers == null || buffer == null || replyOwed)
            {
                return replyOwed ? Libc.EBUSY : Libc.EINVAL;
            }

            // A reply left in the read FIFO (a run killed mid-call, say) would otherwise be taken for this call's. The
            // mailbox has no owner or lock: another process using it at the same time would collide with us anyway.
            for (int i = 0; i < FifoDepth && (Libc.Read32(registers + Read0Status) & Empty) == 0; i++)
            {
                Libc.Read32(registers + Read0);
            }

            buffer[0] = 8 * 4;
            buffer[1] = 0;
            buffer[2] = tag;
            buffer[3] = 8;
            buffer[4] = 8;
            buffer[5] = gpio;
            buffer[6] = state;
            buffer[7] = 0;

            long deadline = Clock.MonotonicNanoseconds + TimeoutNanoseconds;
            while ((Libc.Read32(registers + Write1Status) & Full) != 0)
            {
                if (Clock.MonotonicNanoseconds > deadline)
                {
                    return Libc.ETIMEDOUT;
                }

                Clock.SleepUntil(Clock.MonotonicNanoseconds + PollNanoseconds);
            }

            // The message must be in memory before the VideoCore hears about it.
            Libc.MemoryBarrier();
            Libc.Write32(registers + Write1, busAddress | PropertyChannel);
            replyOwed = true;
            if (!WaitForReply(deadline))
            {
                return Libc.ETIMEDOUT;
            }

            replyOwed = false;

            // buffer[1]: 0x80000000 when the firmware handled the message. buffer[4] bit 31 marks a tag response: GET
            // sets it, SET doesn't (seen on the Pi 4), so it's required only where a value comes back.
            bool handled = buffer[1] == ResponseSuccess && (tag != GetGpioState || (buffer[4] & ResponseSuccess) != 0);
            return handled ? 0 : Libc.EIO;
        }

        // Reads the FIFO until our buffer's address comes back; the barrier keeps the buffer reads after it.
        private bool WaitForReply(long deadline)
        {
            while (true)
            {
                if ((Libc.Read32(registers + Read0Status) & Empty) == 0)
                {
                    if (Libc.Read32(registers + Read0) == (busAddress | PropertyChannel))
                    {
                        Libc.MemoryBarrier();
                        return true;
                    }
                }
                else
                {
                    Clock.SleepUntil(Clock.MonotonicNanoseconds + PollNanoseconds);
                }

                // every pass, so a FIFO that never empties (or a stuck status register) still times out
                if (Clock.MonotonicNanoseconds > deadline)
                {
                    return false;
                }
            }
        }

        #endregion

        #region Fields

        private const ulong RegistersPhysical = 0xfe00b880;
        private const nuint RegisterSpan = 0x40;
        private const nuint BufferSize = 4096;
        private const int Read0 = 0x00 / 4;
        private const int Read0Status = 0x18 / 4;
        private const int Write1 = 0x20 / 4;
        private const int Write1Status = 0x38 / 4;
        private const uint Full = 0x80000000;
        private const uint Empty = 0x40000000;
        private const uint PropertyChannel = 8;
        private const int FifoDepth = 8;
        private const uint GetGpioState = 0x00030041;
        private const uint SetGpioState = 0x00038041;
        private const uint ResponseSuccess = 0x80000000;
        private const long TimeoutNanoseconds = 1000000000;
        private const long PollNanoseconds = 100000;

        private uint* registers;
        private uint* buffer;
        private uint busAddress;
        private int memoryFd;
        private bool hasMemoryFd;
        private bool replyOwed;

        #endregion
    }
}
