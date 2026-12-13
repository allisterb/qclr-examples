#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace QClrExamples.Vision
{
    /// <summary>
    /// CameraFeed's shared memory (FrameRing's layout), mapped read-only, and the reader side of its per-slot seqlock.
    /// One thread uses it. <see cref="TryOpen"/> returns null until the object exists at full size with its magic and
    /// version set; the mapping lasts until <see cref="Dispose"/>, after which reading throws.
    /// </summary>
    // SAFETY: the mapping is FrameRing.TotalSize bytes, PROT_READ, made only after lseek showed the object is at least
    // that long. Trust assumption: the object is CameraFeed's, which seals it against resizing before writing its magic;
    // other processes of the same user are trusted not to replace or resize it. If one does (shrinks it before the seal,
    // or plants an unsealed one), the worst case is SIGBUS, a crash, never a read outside the mapping. Every offset read
    // is a FrameRing constant inside the header, or inside slot `latest` after `latest` < Slots is checked; the u32 and
    // u64 fields are aligned to their size (the slots start on 64-byte boundaries). The data copy is TensorBytes from
    // the slot's data offset, which SlotSize covers. Dispose unmaps once and nulls the pointer, and every read checks
    // it first. The seqlock's ordering (Volatile.Read an acquire, Interlocked.MemoryBarrier a full barrier) was checked
    // for Mono's arm64 JIT (ldar, dmb ish; task 0023 step 0), not its interpreter.
    internal sealed unsafe class FrameReader : IDisposable
    {
        #region Constructors

        private FrameReader(byte* memory)
        {
            this.memory = memory;
            WriterPid = (int)Read32(FrameRing.WriterPidOffset);
            ResultChid = (int)Read32(FrameRing.ResultChidOffset);
            Nonce = Read32(FrameRing.NonceOffset) | (ulong)Read32(FrameRing.NonceOffset + 4) << 32;
        }

        #endregion

        #region Properties

        public int WriterPid { get; }

        public int ResultChid { get; }

        /// <summary>CameraFeed's start time: a new value means a new CameraFeed.</summary>
        public ulong Nonce { get; }

        #endregion

        #region Methods

        /// <summary>The object mapped, or null if it's missing, short, or not yet stamped with magic and version.</summary>
        public static FrameReader? TryOpen()
        {
            int fd = shm_open(FrameRing.Name, ReadOnly, 0);
            if (fd < 0)
            {
                return null;
            }

            try
            {
                if (lseek(fd, 0, SeekEnd) < FrameRing.TotalSize)
                {
                    return null;
                }

                byte* map = (byte*)mmap(null, (nuint)FrameRing.TotalSize, ProtRead, MapShared, fd, 0);
                if (map == (byte*)-1)
                {
                    return null;
                }

                // SAFETY: offsets 0 and 4, inside the TotalSize-byte mapping just made
                if (Volatile.Read(ref *(uint*)map) != FrameRing.Magic ||
                    Volatile.Read(ref *(uint*)(map + FrameRing.VersionOffset)) != FrameRing.Version)
                {
                    munmap(map, (nuint)FrameRing.TotalSize);
                    return null;
                }

                return new FrameReader(map);
            }
            finally
            {
                close(fd);
            }
        }

        /// <summary>Whether a stamped object exists now, this one or another.</summary>
        public static bool Exists()
        {
            using var probe = TryOpen();
            return probe != null;
        }

        /// <summary>Whether the object is still there under the same nonce (a new CameraFeed makes a new one).</summary>
        public bool IsCurrent()
        {
            using var other = TryOpen();
            return other != null && other.Nonce == Nonce;
        }

        /// <summary>
        /// Copies the newest slot's tensor into <paramref name="tensor"/> (TensorBytes long). False when the slot index
        /// is invalid, the slot is being written (odd seq), the length is wrong, or the copy was torn.
        /// </summary>
        /// <exception cref="ObjectDisposedException">After <see cref="Dispose"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="tensor"/> isn't TensorBytes long.</exception>
        public bool TryRead(byte[] tensor, out uint frameSeq, out long completedNs, out Skip skip)
        {
            ObjectDisposedException.ThrowIf(memory == null, this);
            if (tensor.Length != FrameRing.TensorBytes)
            {
                throw new ArgumentException("not TensorBytes long", nameof(tensor));
            }

            frameSeq = 0;
            completedNs = 0;
            uint latest = Read32(FrameRing.LatestOffset);
            if (latest >= FrameRing.Slots)
            {
                skip = Skip.Index;
                return false;
            }

            byte* slot = memory + FrameRing.SlotOffset((int)latest);
            uint first = Volatile.Read(ref *(uint*)(slot + FrameRing.SeqOffset));
            if ((first & 1) != 0)
            {
                skip = Skip.Writing;
                return false;
            }

            frameSeq = *(uint*)(slot + FrameRing.FrameSeqOffset);
            completedNs = *(long*)(slot + FrameRing.CompletedOffset);
            uint length = *(uint*)(slot + FrameRing.LengthOffset);
            // SAFETY: TensorBytes from the data offset ends inside the slot (DataOffset + TensorBytes <= SlotSize)
            new ReadOnlySpan<byte>(slot + FrameRing.DataOffset, FrameRing.TensorBytes).CopyTo(tensor);
            Interlocked.MemoryBarrier();
            uint second = Volatile.Read(ref *(uint*)(slot + FrameRing.SeqOffset));
            skip = first != second ? Skip.Torn : length != FrameRing.TensorBytes ? Skip.Length : Skip.None;
            return skip == Skip.None;
        }

        public void Dispose()
        {
            if (memory != null)
            {
                munmap(memory, (nuint)FrameRing.TotalSize);
                memory = null;
            }
        }

        private uint Read32(int offset)
        {
            ObjectDisposedException.ThrowIf(memory == null, this);
            return Volatile.Read(ref *(uint*)(memory + offset));
        }

        // SAFETY: plain libc calls; the pointer arguments are the mapping above, or null for mmap's hint
        [DllImport("libc")]
        private static extern int shm_open(string name, int flags, int mode);

        [DllImport("libc")]
        private static extern long lseek(int fd, long offset, int whence);

        [DllImport("libc")]
        private static extern void* mmap(void* address, nuint length, int protection, int flags, int fd, long offset);

        [DllImport("libc")]
        private static extern int munmap(void* address, nuint length);

        [DllImport("libc")]
        private static extern int close(int fd);

        #endregion

        #region Fields

        // QNX 8's values (fcntl.h, sys/mman.h, unistd.h)
        private const int ReadOnly = 0, ProtRead = 0x100, MapShared = 1, SeekEnd = 2;

        private byte* memory;

        #endregion

        #region Child types

        /// <summary>Why a read gave no frame.</summary>
        public enum Skip
        {
            None,
            Index,
            Writing,
            Torn,
            Length,
        }

        #endregion
    }
}
