// The protocol between CameraFeed (Tier 0) and Classifier (Tier 2), linked into both (task 0023): the shared memory's
// layout, the pulse codes, result packing, frameSeq reconstruction and validation, and the YUY2 crop-scale. No I/O:
// each side reads and writes the memory through its own accessor. It compiles for netrt1.0 (no GC, no exceptions on
// the normal path) and net10.0 alike.
using System;

namespace QClrExamples.Vision
{
    /// <summary>Why Tier 0 rejected a pulse (None: accepted). Each reason is counted on its own.</summary>
    public enum Reject
    {
        None,
        Kernel,
        Code,
        Flood,
        Sender,
        Window,
        Range,
        Rate,
        Connect, // last: CameraFeed sizes its counters by it
    }

    public static class FrameRing
    {
        #region Methods

        /// <summary>A result pulse's value: class in bits 0-9, score (permille) in 10-19, frameSeq's low 12 bits in 20-31.</summary>
        public static int Pack(int classIndex, int score, uint frameSeq) =>
            (int)(((uint)classIndex & 0x3FF) | (((uint)score & 0x3FF) << 10) | ((frameSeq & SeqMask) << 20));

        public static int ClassOf(int value) => value & 0x3FF;

        public static int ScoreOf(int value) => (value >> 10) & 0x3FF;

        public static uint SeqLowOf(int value) => (uint)value >> 20;

        /// <summary>
        /// The newest frameSeq at or before <paramref name="current"/> whose low 12 bits are <paramref name="low"/>.
        /// frameSeq is Tier 0's gap-free counter, so current minus the result is exactly (current - low) &amp; 0xFFF,
        /// across uint wrap too.
        /// </summary>
        public static uint Reconstruct(uint current, uint low) => current - ((current - low) & SeqMask);

        /// <summary>
        /// The reason a pulse with <paramref name="code"/> can't be a hello or a result (None if it may be one):
        /// Kernel for negative codes, Flood for the fuzzer's reserved code, Code for any other unknown code.
        /// </summary>
        public static Reject CheckCode(int code) =>
            code < 0 ? Reject.Kernel :
            code == HelloCode || code == ResultCode ? Reject.None :
            code == FloodCode ? Reject.Flood : Reject.Code;

        /// <summary>
        /// Validates a result pulse, in the spec's order after the code: sender (its scoid must be the accepted hello's;
        /// -1 means none is), window (the reconstructed frameSeq must be one Tier 0 published, at most
        /// <see cref="Window"/> frames before <paramref name="current"/>), range (class and score).
        /// <paramref name="published"/> holds, at frameSeq &amp; 0xFFF, the frameSeq last published there (0: empty).
        /// </summary>
        public static Reject CheckResult(int value, int scoid, int helloScoid, uint current, ReadOnlySpan<uint> published,
            out uint frameSeq)
        {
            frameSeq = Reconstruct(current, SeqLowOf(value));
            if (helloScoid < 0 || scoid != helloScoid)
            {
                return Reject.Sender;
            }

            if (current - frameSeq > Window || published.Length != TableSize || frameSeq == 0 ||
                published[(int)(frameSeq & SeqMask)] != frameSeq)
            {
                return Reject.Window;
            }

            return ClassOf(value) >= Classes || ScoreOf(value) > 1000 ? Reject.Range : Reject.None;
        }

        /// <summary>Whether a result for <paramref name="frameSeq"/> answers the doorbell for <paramref name="doorbellSeq"/> (it's that frame or newer).</summary>
        public static bool Answers(uint frameSeq, uint doorbellSeq) => (int)(frameSeq - doorbellSeq) >= 0;

        /// <summary>Offset of slot <paramref name="index"/> (0 to <see cref="Slots"/> - 1).</summary>
        public static int SlotOffset(int index) => HeaderSize + index * SlotSize;

        /// <summary>
        /// Center-crops a YUY2 frame (<paramref name="width"/> × <paramref name="height"/>, width even) to a square and
        /// scales it, nearest neighbour, to <see cref="Side"/> × <see cref="Side"/> RGB24 (HWC) in
        /// <paramref name="rgb"/>, with BT.601's integer formulas (task 0022's). False, writing nothing, if a size is
        /// wrong. <paramref name="columns"/> is scratch for Side ints (the caller's stack).
        /// </summary>
        public static bool CropScale(ReadOnlySpan<byte> yuy2, int width, int height, Span<byte> rgb, Span<int> columns)
        {
            if (width < 2 || height < 2 || (width & 1) != 0 || yuy2.Length < (long)width * height * 2 ||
                rgb.Length < TensorBytes || columns.Length < Side)
            {
                return false;
            }

            int square = width < height ? width : height;
            int left = (width - square) / 2, top = (height - square) / 2;
            for (int x = 0; x < Side; x++)
            {
                columns[x] = left + x * square / Side;
            }

            int o = 0;
            for (int y = 0; y < Side; y++)
            {
                var row = yuy2.Slice((top + y * square / Side) * width * 2, width * 2);
                for (int x = 0; x < Side; x++)
                {
                    int sx = columns[x], pair = (sx & ~1) * 2;
                    int luma = row[pair + (sx & 1) * 2], u = row[pair + 1] - 128, v = row[pair + 3] - 128;
                    int c = 298 * (luma - 16) + 128;
                    rgb[o] = Clamp((c + 409 * v) >> 8);
                    rgb[o + 1] = Clamp((c - 100 * u - 208 * v) >> 8);
                    rgb[o + 2] = Clamp((c + 516 * u) >> 8);
                    o += 3;
                }
            }

            return true;
        }

        private static byte Clamp(int value) => (byte)(value < 0 ? 0 : value > 255 ? 255 : value);

        #endregion

        #region Fields

        /// <summary>The object's name (<c>/dev/shmem/qclr-vision</c>).</summary>
        public const string Name = "/qclr-vision";

        /// <summary>'QVF1' as a little-endian u32, written last at creation.</summary>
        public const uint Magic = 0x31465651;
        public const uint Version = 1;
        public const uint FormatRgb24 = 1;

        // header offsets (u32 fields unless noted)
        public const int MagicOffset = 0, VersionOffset = 4, SlotsOffset = 8, SlotSizeOffset = 12, WidthOffset = 16,
            HeightOffset = 20, FormatOffset = 24, WriterPidOffset = 28, ResultChidOffset = 32, LatestOffset = 36,
            NonceOffset = 40; // u64: low word, then high

        // slot offsets, from the slot's start (completedNs is a u64: low word, then high)
        public const int SeqOffset = 0, FrameSeqOffset = 4, CompletedOffset = 8, LengthOffset = 16, DataOffset = 32;

        /// <summary>The tensor's side, in pixels.</summary>
        public const int Side = 224;
        public const int TensorBytes = Side * Side * 3;
        public const int Slots = 3;
        public const int HeaderSize = 64;

        /// <summary>A slot: its 32-byte header and the tensor, rounded up to 64 bytes.</summary>
        public const int SlotSize = (DataOffset + TensorBytes + 63) & ~63;
        public const int TotalSize = HeaderSize + Slots * SlotSize;

        // pulse codes
        public const int FrameReadyCode = 1, HelloCode = 2, ResultCode = 4, FloodCode = 10;

        /// <summary>frameSeq's bits carried in a result.</summary>
        public const uint SeqMask = 0xFFF;
        public const int TableSize = 4096;

        /// <summary>The oldest frame a result may answer: 2 s at 15 fps.</summary>
        public const uint Window = 30;
        public const int Classes = 1000;

        #endregion
    }
}
