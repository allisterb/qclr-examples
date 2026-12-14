// SAFETY MODULE: libc's POSIX scheduling calls, the ones Python's os.sched_setscheduler / sched_getparam /
// sched_getscheduler make, so both halves of the benchmark set their priority the same way. struct sched_param is
// passed as a 64-byte blob (QNX's is 48: priority, current priority, and the sporadic-server fields), with
// sched_priority at offset 0 and the rest zero.
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace QClrExamples.Vision
{
    internal static class Sched
    {
        #region Methods
        /// <summary>SCHED_FIFO at priority for the calling process's threads from now on (pid 0), as bench.py does.</summary>
        public static void SetFifo(int priority)
        {
            var p = new SchedParam { Priority = priority };
            if (sched_setscheduler(0, Fifo, ref p) == -1)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "sched_setscheduler");
            }
        }

        public static int Policy() => sched_getscheduler(0);

        public static int Priority()
        {
            var p = new SchedParam();
            return sched_getparam(0, ref p) == -1 ? -1 : p.Priority;
        }

        #endregion

        #region Child types
        [StructLayout(LayoutKind.Explicit, Size = 64)]
        private struct SchedParam
        {
            [FieldOffset(0)] public int Priority;
        }

        #endregion

        #region Fields
        private const int Fifo = 1; // SCHED_FIFO on QNX
        private const string Libc = "libc.so.6";
        #endregion

        #region Native

        // SAFETY: reads a 48-byte struct sched_param from a 64-byte pinned blob; scalars otherwise.
        [DllImport(Libc, SetLastError = true)] private static extern int sched_setscheduler(int pid, int policy, ref SchedParam param);
        // SAFETY: writes at most 48 bytes into the 64-byte blob.
        [DllImport(Libc, SetLastError = true)] private static extern int sched_getparam(int pid, ref SchedParam param);
        // SAFETY: scalar in and out.
        [DllImport(Libc)] private static extern int sched_getscheduler(int pid);
        #endregion
    }
}
