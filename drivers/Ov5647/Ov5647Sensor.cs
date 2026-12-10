using System;
using QClr.Rt.Qnx;

namespace QClrExamples.Ov5647
{
    /// <summary>
    /// The OV5647 image sensor's control interface: SCCB (I2C) at 0x36, 16-bit register addresses, 8-bit values.
    /// The sensor only answers while the camera board's Power Enable (CAM_IO0) is high.
    /// </summary>
    internal static class Ov5647Sensor
    {
        #region Methods

        /// <summary>Whether the sensor ACKs its address: 0, or errno (EIO when nothing answers).</summary>
        public static int Probe(ref I2cBus bus)
        {
            Span<byte> register = stackalloc byte[2];
            register[0] = ChipIdHigh >> 8;
            register[1] = ChipIdHigh & 0xFF;
            return bus.Write(Address, register);
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutNanoseconds"/> for the sensor to ACK after power-up; the time it took in
        /// <paramref name="elapsedNanoseconds"/>. Errno (ETIMEDOUT).
        /// </summary>
        public static int WaitUntilReady(ref I2cBus bus, long timeoutNanoseconds, out long elapsedNanoseconds)
        {
            long start = Clock.MonotonicNanoseconds;
            while (true)
            {
                int error = Probe(ref bus);
                elapsedNanoseconds = Clock.MonotonicNanoseconds - start;
                if (error == 0)
                {
                    return 0;
                }

                if (elapsedNanoseconds > timeoutNanoseconds)
                {
                    return Libc.ETIMEDOUT;
                }

                Clock.SleepUntil(Clock.MonotonicNanoseconds + 1000000);
            }
        }

        /// <summary>Reads <paramref name="values"/>.Length registers from <paramref name="register"/> on. Errno.</summary>
        public static int Read(ref I2cBus bus, ushort register, Span<byte> values)
        {
            Span<byte> address = stackalloc byte[2];
            address[0] = (byte)(register >> 8);
            address[1] = (byte)register;
            return bus.WriteRead(Address, address, values);
        }

        public static int Write(ref I2cBus bus, ushort register, byte value)
        {
            Span<byte> message = stackalloc byte[3];
            message[0] = (byte)(register >> 8);
            message[1] = (byte)register;
            message[2] = value;
            return bus.Write(Address, message);
        }

        /// <summary>The chip ID (0x300A-B): 0x5647 for an OV5647. Errno.</summary>
        public static int ReadChipId(ref I2cBus bus, out ushort id)
        {
            Span<byte> value = stackalloc byte[2];
            int error = Read(ref bus, ChipIdHigh, value);
            id = error == 0 ? (ushort)(value[0] << 8 | value[1]) : (ushort)0;
            return error;
        }

        /// <summary>
        /// Software reset (0x0103 bit 0): every register back to its default, the sensor in standby. The bit clears
        /// itself; waits briefly for the sensor to come back. Errno.
        /// </summary>
        public static int Reset(ref I2cBus bus)
        {
            int error = Write(ref bus, SoftwareReset, 1);
            if (error == 0)
            {
                Clock.SleepUntil(Clock.MonotonicNanoseconds + ResetSettleNanoseconds);
            }

            return error;
        }

        #endregion

        #region Fields

        public const byte Address = 0x36;
        public const ushort ExpectedChipId = 0x5647;
        public const ushort ChipIdHigh = 0x300A;
        public const ushort Revision = 0x302A;
        public const ushort SoftwareReset = 0x0103;

        private const long ResetSettleNanoseconds = 5000000;

        #endregion
    }
}
