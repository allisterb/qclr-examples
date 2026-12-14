// SAFETY MODULE: P/Invokes into TensorFlow Lite's C API (tensorflow/lite/core/c/c_api.h, 2.21), the same
// libtensorflow-lite.so QNX's tflite-runtime package gives Python. Handles are opaque pointers owned by the
// Interpreter class below; tensor data crosses in one bulk copy each way (TfLiteTensorCopyFromBuffer/ToBuffer), with
// the byte count checked against TfLiteTensorByteSize by TFLite itself.
using System;
using System.Runtime.InteropServices;

namespace QClrExamples.Vision
{
    internal static class TfLiteNative
    {
        const string Lib = "tensorflow-lite"; // Mono probes libtensorflow-lite.so on LD_LIBRARY_PATH

        // SAFETY: a NUL-terminated path in, an owned model (or null) out; freed with TfLiteModelDelete.
        [DllImport(Lib)] internal static extern IntPtr TfLiteModelCreateFromFile(string path);
        // SAFETY: frees a model from TfLiteModelCreateFromFile, once, after its interpreter is deleted.
        [DllImport(Lib)] internal static extern void TfLiteModelDelete(IntPtr model);
        // SAFETY: an owned options object; freed with TfLiteInterpreterOptionsDelete.
        [DllImport(Lib)] internal static extern IntPtr TfLiteInterpreterOptionsCreate();
        // SAFETY: frees an options object, once.
        [DllImport(Lib)] internal static extern void TfLiteInterpreterOptionsDelete(IntPtr options);
        // SAFETY: scalar setter on a live options object.
        [DllImport(Lib)] internal static extern void TfLiteInterpreterOptionsSetNumThreads(IntPtr options, int threads);
        // SAFETY: live model and options in (both may be freed after this per the API, the model only after the
        // interpreter); an owned interpreter (or null) out.
        [DllImport(Lib)] internal static extern IntPtr TfLiteInterpreterCreate(IntPtr model, IntPtr options);
        // SAFETY: frees an interpreter, once; its tensors die with it.
        [DllImport(Lib)] internal static extern void TfLiteInterpreterDelete(IntPtr interpreter);
        // SAFETY: status return on a live interpreter.
        [DllImport(Lib)] internal static extern int TfLiteInterpreterAllocateTensors(IntPtr interpreter);
        // SAFETY: status return on a live interpreter whose input was copied in.
        [DllImport(Lib)] internal static extern int TfLiteInterpreterInvoke(IntPtr interpreter);
        // SAFETY: a borrowed tensor owned by the interpreter (valid until it is deleted or reallocated).
        [DllImport(Lib)] internal static extern IntPtr TfLiteInterpreterGetInputTensor(IntPtr interpreter, int index);
        // SAFETY: a borrowed tensor, as above.
        [DllImport(Lib)] internal static extern IntPtr TfLiteInterpreterGetOutputTensor(IntPtr interpreter, int index);
        // SAFETY: reads of a borrowed, live tensor.
        [DllImport(Lib)] internal static extern int TfLiteTensorType(IntPtr tensor);
        // SAFETY: as above.
        [DllImport(Lib)] internal static extern int TfLiteTensorNumDims(IntPtr tensor);
        // SAFETY: as above; index < NumDims.
        [DllImport(Lib)] internal static extern int TfLiteTensorDim(IntPtr tensor, int index);
        // SAFETY: as above.
        [DllImport(Lib)] internal static extern UIntPtr TfLiteTensorByteSize(IntPtr tensor);
        // SAFETY: the XNNPACK delegate options are returned by value; in 2.21 the struct is 56 bytes (the function
        // zeroes 56 and sets flags), so a 64-byte blittable blob holds it whole. Only num_threads (offset 0, an int32
        // since the delegate's first release) is changed. The header isn't in QNX's package, hence no full struct.
        [DllImport(Lib)] internal static extern XnnPackOptions TfLiteXNNPackDelegateOptionsDefault();
        // SAFETY: options are read during the call only; an owned delegate (or null) out, freed with
        // TfLiteXNNPackDelegateDelete after every interpreter using it is deleted.
        [DllImport(Lib)] internal static extern IntPtr TfLiteXNNPackDelegateCreate(ref XnnPackOptions options);
        // SAFETY: frees a delegate, once, after its interpreter.
        [DllImport(Lib)] internal static extern void TfLiteXNNPackDelegateDelete(IntPtr delegate_);
        // SAFETY: a pointer to the live delegate's own options (read only, to check num_threads took).
        [DllImport(Lib)] internal static extern IntPtr TfLiteXNNPackDelegateGetOptions(IntPtr delegate_);
        // SAFETY: the options keep a borrowed delegate pointer; the delegate outlives the interpreter (see Interpreter).
        [DllImport(Lib)] internal static extern void TfLiteInterpreterOptionsAddDelegate(IntPtr options, IntPtr delegate_);
        // SAFETY: copies size bytes from a pinned managed array; TFLite returns an error unless size equals the
        // tensor's byte size, so it never reads past the array (whose length the caller checked too).
        [DllImport(Lib)] internal static extern int TfLiteTensorCopyFromBuffer(IntPtr tensor, float[] data, UIntPtr size);
        // SAFETY: copies size bytes into a pinned managed array; size is checked against the tensor's byte size as above.
        [DllImport(Lib)] internal static extern int TfLiteTensorCopyToBuffer(IntPtr tensor, float[] data, UIntPtr size);
    }

    /// <summary>TfLiteXNNPackDelegateOptions as an opaque 64-byte blob with num_threads at offset 0.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct XnnPackOptions
    {
        [FieldOffset(0)] public int NumThreads;
    }

    /// <summary>One float32 model, its interpreter and its single input and output tensors.</summary>
    internal sealed class Interpreter : IDisposable
    {
        #region Constructors
        /// <summary>xnnpack adds the XNNPACK delegate with the same thread count, as tflite_runtime's Python Interpreter
        /// does by default (the C API's interpreter doesn't). Everything made before a failure is freed.</summary>
        public Interpreter(string modelPath, int threads, bool xnnpack)
        {
            var options = IntPtr.Zero;
            try
            {
                model = TfLiteNative.TfLiteModelCreateFromFile(modelPath);
                if (model == IntPtr.Zero)
                {
                    throw new InvalidOperationException($"TFLite could not load {modelPath}");
                }
                options = TfLiteNative.TfLiteInterpreterOptionsCreate();
                if (options == IntPtr.Zero)
                {
                    throw new InvalidOperationException("TFLite could not create interpreter options");
                }
                TfLiteNative.TfLiteInterpreterOptionsSetNumThreads(options, threads);
                if (xnnpack)
                {
                    var x = TfLiteNative.TfLiteXNNPackDelegateOptionsDefault();
                    x.NumThreads = threads;
                    xnn = TfLiteNative.TfLiteXNNPackDelegateCreate(ref x);
                    if (xnn == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("TFLite could not create the XNNPACK delegate");
                    }
                    var live = TfLiteNative.TfLiteXNNPackDelegateGetOptions(xnn);
                    // SAFETY: live points at the delegate's own options struct (at least 56 bytes); num_threads is
                    // its first int32. Read once, while the delegate exists.
                    var took = live == IntPtr.Zero ? -1 : Marshal.ReadInt32(live);
                    if (took != threads)
                    {
                        throw new InvalidOperationException($"XNNPACK options layout mismatch: num_threads reads {took}");
                    }
                    TfLiteNative.TfLiteInterpreterOptionsAddDelegate(options, xnn);
                }
                handle = TfLiteNative.TfLiteInterpreterCreate(model, options);
                if (handle == IntPtr.Zero)
                {
                    throw new InvalidOperationException("TFLite could not create an interpreter");
                }
                Check(TfLiteNative.TfLiteInterpreterAllocateTensors(handle), "AllocateTensors");
                input = TfLiteNative.TfLiteInterpreterGetInputTensor(handle, 0);
                output = TfLiteNative.TfLiteInterpreterGetOutputTensor(handle, 0);
                if (input == IntPtr.Zero || output == IntPtr.Zero
                    || TfLiteNative.TfLiteTensorType(input) != Float32 || TfLiteNative.TfLiteTensorType(output) != Float32)
                {
                    throw new InvalidOperationException("expected a float32 model with one input and one output");
                }
                InputShape = Shape(input);
                OutputShape = Shape(output);
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                if (options != IntPtr.Zero)
                {
                    TfLiteNative.TfLiteInterpreterOptionsDelete(options);
                }
            }
        }
        #endregion

        #region Properties
        public int[] InputShape { get; } = Array.Empty<int>();
        public int[] OutputShape { get; } = Array.Empty<int>();
        #endregion

        #region Methods
        public void SetInput(float[] data) => Check(TfLiteNative.TfLiteTensorCopyFromBuffer(input, data, Bytes(input, data)), "CopyFromBuffer");

        public void Invoke() => Check(TfLiteNative.TfLiteInterpreterInvoke(handle), "Invoke");

        public void GetOutput(float[] data) => Check(TfLiteNative.TfLiteTensorCopyToBuffer(output, data, Bytes(output, data)), "CopyToBuffer");

        /// <summary>Frees the interpreter, then the delegate, then the model (each only if made, each once).</summary>
        public void Dispose()
        {
            if (handle != IntPtr.Zero)
            {
                TfLiteNative.TfLiteInterpreterDelete(handle);
                handle = IntPtr.Zero;
            }
            if (xnn != IntPtr.Zero)
            {
                TfLiteNative.TfLiteXNNPackDelegateDelete(xnn);
                xnn = IntPtr.Zero;
            }
            if (model != IntPtr.Zero)
            {
                TfLiteNative.TfLiteModelDelete(model);
                model = IntPtr.Zero;
            }
        }

        private static UIntPtr Bytes(IntPtr tensor, float[] data)
        {
            var size = (ulong)TfLiteNative.TfLiteTensorByteSize(tensor);
            if (size != (ulong)data.Length * sizeof(float))
            {
                throw new ArgumentException($"buffer is {data.Length} floats, tensor is {size} bytes");
            }
            return (UIntPtr)size;
        }

        private static int[] Shape(IntPtr t)
        {
            var dims = new int[TfLiteNative.TfLiteTensorNumDims(t)];
            for (var i = 0; i < dims.Length; i++)
            {
                dims[i] = TfLiteNative.TfLiteTensorDim(t, i);
            }
            return dims;
        }

        private static void Check(int status, string what)
        {
            if (status != 0)
            {
                throw new InvalidOperationException($"TFLite {what} failed with status {status}");
            }
        }
        #endregion

        #region Fields
        private const int Float32 = 1; // kTfLiteFloat32
        private readonly IntPtr input, output;
        private IntPtr model, xnn, handle;
        #endregion
    }
}
