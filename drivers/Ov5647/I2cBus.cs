using System;
using QClr.Rt.Qnx;

namespace QClrExamples.Ov5647
{
    /// <summary>
    /// A QNX I2C bus (an <c>i2c-*</c> resource manager such as <c>/dev/i2c0</c>), driven with the devctls from
    /// <c>hw/i2c.h</c>: each call is a header (7-bit address, length, stop) followed by the data.
    /// </summary>
    // SAFETY: messages are stackalloc'd at header + MaxData bytes, and send and receive are refused above MaxData, so
    // every index and the length given to devctl (header + the longer of the two) stay inside the message; the header
    // words are 4-aligned at its start (stackalloc memory is 16-byte aligned on x64 and arm64). The path buffer is 64
    // bytes, bounded by CopyCString. fd is valid only between this instance's Open and Close: a copy of an open bus
    // would share it, so users keep one instance and use it in place (PanTilt holds it in a static field).
    internal unsafe struct I2cBus
    {
        #region Methods

        /// <summary>
        /// Opens <paramref name="path"/> (ASCII). Errno (ENOENT: no I2C driver is running for that bus; EBUSY: already
        /// open).
        /// </summary>
        public int Open(string path)
        {
            if (isOpen)
            {
                return Libc.EBUSY;
            }

            byte* name = stackalloc byte[64];
            if (!Libc.CopyCString(path, name, 64))
            {
                return Libc.EINVAL;
            }

            int opened = Libc.Open(name, Libc.OpenReadWrite);
            if (opened < 0)
            {
                return Libc.Errno();
            }

            fd = opened;
            isOpen = true;
            return 0;
        }

        /// <summary>Writes <paramref name="data"/> to device <paramref name="address"/>, then a stop. Errno (EIO: no ACK).</summary>
        public int Write(byte address, ReadOnlySpan<byte> data)
        {
            if (!isOpen || data.Length > MaxData)
            {
                return Libc.EINVAL;
            }

            byte* message = stackalloc byte[SendHeader + MaxData];
            uint* header = (uint*)message;
            header[0] = address;
            header[1] = SevenBit;
            header[2] = (uint)data.Length;
            header[3] = 1;
            for (int i = 0; i < data.Length; i++)
            {
                message[SendHeader + i] = data[i];
            }

            return Libc.Devctl(fd, Send, message, (nuint)(SendHeader + data.Length), null);
        }

        /// <summary>
        /// Writes <paramref name="send"/>, then (repeated start) reads <paramref name="receive"/>.Length bytes, then a
        /// stop. Errno.
        /// </summary>
        public int WriteRead(byte address, ReadOnlySpan<byte> send, Span<byte> receive)
        {
            if (!isOpen || send.Length > MaxData || receive.Length > MaxData)
            {
                return Libc.EINVAL;
            }

            byte* message = stackalloc byte[SendReceiveHeader + MaxData];
            uint* header = (uint*)message;
            header[0] = address;
            header[1] = SevenBit;
            header[2] = (uint)send.Length;
            header[3] = (uint)receive.Length;
            header[4] = 1;
            for (int i = 0; i < send.Length; i++)
            {
                message[SendReceiveHeader + i] = send[i];
            }

            // The driver returns the received bytes in place of the sent ones, after the header.
            int length = SendReceiveHeader + Math.Max(send.Length, receive.Length);
            int error = Libc.Devctl(fd, SendReceive, message, (nuint)length, null);
            if (error == 0)
            {
                for (int i = 0; i < receive.Length; i++)
                {
                    receive[i] = message[SendReceiveHeader + i];
                }
            }

            return error;
        }

        public void Close()
        {
            if (isOpen)
            {
                Libc.Close(fd);
                isOpen = false;
            }
        }

        #endregion

        #region Fields

        private const int MaxData = 64;
        private const int SendHeader = 16;           // i2c_send_t
        private const int SendReceiveHeader = 20;    // i2c_sendrecv_t
        private const uint SevenBit = 2;             // I2C_ADDRFMT_7BIT

        // __DIOT/__DIOTF(_DCMD_MISC (5), n, header): size << 16 | class << 8 | n | direction
        private const int Send = unchecked((int)(0x80000000 | (SendHeader << 16) | (5 << 8) | 5));
        private const int SendReceive = unchecked((int)(0xC0000000 | (SendReceiveHeader << 16) | (5 << 8) | 7));

        private int fd;
        private bool isOpen;

        #endregion
    }
}
