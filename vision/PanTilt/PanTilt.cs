using System;
using QClrExamples.Ov5647;

namespace QClrExamples.Vision
{
    /// <summary>
    /// The PiCar-X camera head: pan on PWM P0 and tilt on P1 of a Robot HAT (its microcontroller at I2C 0x14), over a
    /// QNX I2C bus such as <c>/dev/i2c1</c>. One head per HAT, so static: the bus's descriptor can't be copied. Angles
    /// are in tenths of a degree, 0 centred, clamped to ±90°. Open, Move and Release return an errno (0: done; EIO: the
    /// HAT didn't answer; EINVAL: not open). No unsafe code here: the bus (drivers/Ov5647/I2cBus.cs) holds it.
    /// </summary>
    public static class PanTilt
    {
        #region Methods

        /// <summary>
        /// Opens <paramref name="path"/> and sets P0-P3's timer to 50 Hz; on failure the bus is closed again.
        /// </summary>
        public static int Open(string path)
        {
            int error = bus.Open(path);
            if (error != 0)
            {
                return error;
            }

            error = Write(TimerPrescaler, Prescaler - 1);
            if (error == 0)
            {
                error = Write(TimerPeriod, Period);
            }

            if (error != 0)
            {
                bus.Close();
            }

            return error;
        }

        /// <summary>
        /// Moves both servos, pan first. On a tilt failure pan has already moved: a closed loop corrects it on its next
        /// step.
        /// </summary>
        public static int Move(int panTenths, int tiltTenths)
        {
            int error = Write(Compare + PanChannel, Counts(panTenths));
            return error != 0 ? error : Write(Compare + TiltChannel, Counts(tiltTenths));
        }

        /// <summary>Stops both servos' pulses: they go limp.</summary>
        public static int Release()
        {
            int error = Write(Compare + PanChannel, 0);
            int tilt = Write(Compare + TiltChannel, 0);
            return error != 0 ? error : tilt;
        }

        public static void Close() => bus.Close();

        /// <summary>Timer counts for an angle: 500-2500 µs for ±90°, in a 20 ms period of <see cref="Period"/> counts.</summary>
        public static int Counts(int tenths)
        {
            int clamped = tenths < -900 ? -900 : tenths > 900 ? 900 : tenths;
            return (1500 + clamped * 1000 / 900) * Period / 20000;
        }

        // the HAT's register write: the register, then the value's high and low bytes
        private static int Write(int register, int value)
        {
            Span<byte> data = stackalloc byte[3];
            data[0] = (byte)register;
            data[1] = (byte)(value >> 8);
            data[2] = (byte)value;
            return bus.Write(Address, data);
        }

        #endregion

        #region Fields

        public const int PanChannel = 0, TiltChannel = 1;

        private const byte Address = 0x14;
        private const int Compare = 0x20, TimerPrescaler = 0x40, TimerPeriod = 0x44;

        // 72 MHz / (352 × 4095) ≈ 50 Hz
        private const int Prescaler = 352, Period = 4095;

        // the only instance: used in place through this field, never copied
        private static I2cBus bus;

        #endregion
    }
}
