using QClr.Rt.Qnx;

namespace QClrExamples.Vision
{
    /// <summary>
    /// Holds the signals that ask a program to stop (SIGHUP, SIGINT, SIGQUIT, SIGPIPE, SIGTERM), so it can notice one,
    /// finish cleanly and only then end. sigprocmask is per thread: Hold before creating threads (they inherit the
    /// mask, so no thread takes a held signal's default action); a thread that already exists and doesn't block them
    /// still can. Restore last, which delivers any still pending.
    /// </summary>
    // SAFETY: pointers only to locals, each one sigset_t: QNX 8's is a single _Uint64t (sys/target_nto.h), signal n at
    // bit n-1. sigprocmask and sigpending read or write it in place and keep no pointer.
    public static unsafe class StopSignals
    {
        #region Methods

        /// <summary>Blocks the stop signals on this thread, saving the old mask. Errno (EBUSY: already holding).</summary>
        public static int Hold()
        {
            if (holding)
            {
                return Libc.EBUSY;
            }

            ulong held = Set;
            ulong old;
            if (Libc.SignalMask(Libc.SigBlock, &held, &old) != 0)
            {
                return Libc.Errno();
            }

            previous = old;
            holding = true;
            return 0;
        }

        /// <summary>Whether a held stop signal is waiting.</summary>
        public static bool Pending()
        {
            ulong pending = 0;
            return sigpending(&pending) == 0 && (pending & Set) != 0;
        }

        /// <summary>Puts the saved mask back: a pending stop signal then takes effect.</summary>
        public static void Restore()
        {
            if (holding)
            {
                ulong old = previous;
                holding = false;
                Libc.SignalMask(Libc.SigSetMask, &old, null);
            }
        }

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "sigpending")]
        private static extern int sigpending(ulong* set);

        #endregion

        #region Fields

        private const int SIGQUIT = 3, SIGPIPE = 13;

        private const ulong Set = 1UL << (Libc.SIGHUP - 1) | 1UL << (Libc.SIGINT - 1) | 1UL << (SIGQUIT - 1)
            | 1UL << (SIGPIPE - 1) | 1UL << (Libc.SIGTERM - 1);

        private static ulong previous;
        private static bool holding;

        #endregion
    }
}
