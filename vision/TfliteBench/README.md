# TfliteBench: C# vs Python for MobileNet v2 on QNX

QNX's [MobileNet TFLite codelab](https://qnx.github.io/codelabs/mobilenet-tflite-qnx/index.html) shows Python as a way
to run ML inference on QNX 8. This benchmark asks what C# on QCLR does with the same job.

The two halves are `bench.py` (Python, written the codelab's way) and `TfliteBench` (C# on QCLR's Mono runtime). They
use:

- the same model: the codelab's `mobilenet_v2_1.0_224.tflite`;
- the same native library: QNX's own `libtensorflow-lite.so` from the `tflite-runtime 2.21` package, with the XNNPACK
  delegate and 4 threads;
- the same input: one raw 640×480 RGB frame, like a camera frame;
- the same resize weights: Pillow's bicubic, which `resize()` uses by default;
- the same timings for each step of a frame:

  | step | what happens |
  |------|--------------|
  | pre | resize to 224×224 and scale to 0..1 |
  | set | copy the input in |
  | invoke | run the model |
  | post | copy the scores out and take the best |

Each half prints one `RESULT` line of JSON: p50, p90, p99, max and mean for each step. A percentile is the sorted
value at floor(n·p/100), worked out the same way on both sides.

## Results

The board is a Raspberry Pi 4 (4 GB) on QNX 8.0, measured on 2026-12-14. Each run is 5 warm-up frames, then 300 timed
frames. Times are in milliseconds, p50 / p99. Both halves label the frame "sweatshirt", with scores of 0.218 (Python)
and 0.225 (C#).

**Idle board**

| step | Python 3.14 (Pillow, numpy) | C# on QCLR Mono |
|------|-----------------------------|-----------------|
| pre (bicubic resize, scale) | **12.0** / 12.1 | 19.4 / 19.5 |
| set    | 0.29 / 0.41 | 0.29 / 0.36 |
| invoke | 39.4 / 40.3 | 39.6 / 40.5 |
| post   | 0.136 / 0.149 | **0.019** / 0.027 |
| **frame** | **51.8** / 52.8 | 59.2 / 60.2 |
| first result after start | 825 | **450** |

**Under load**

Four busy loops run at the default priority, one per core. A frame "misses" if it takes over 66.7 ms (15 fps). On an
idle board neither half misses a frame.

| run | frame p50 | p99 | max | invoke p99 | misses |
|-----|-----------|-----|-----|------------|--------|
| Python, default priority | 515 | 609 | 614 | 580 | 300/300 |
| C#, default priority     | 511 | 587 | 658 | 558 | 300/300 |
| Python, FIFO 20          | 114 | 164 | 167 | 138 | 300/300 |
| C#, FIFO 20              | 130 | 182 | 186 | 137 | 300/300 |

Both halves raise the calling thread to FIFO 20 before loading the model: Python with `os.sched_setscheduler(0,
SCHED_FIFO, 20)`, C# with QClr.Qnx's `Scheduling.Set` (`pthread_setschedparam` on the calling thread, the same effect on
QNX). TFLite's worker threads inherit the priority (`pidin` shows them at `20f`). One more
check helps read these numbers: with the busy loops at priority 1, where they never run ahead of the benchmark,
frames still slow from 52 ms to 92 ms. So the remaining slowdown comes from the Pi 4 itself with four busy cores
(throttling, or shared cache and memory). The scheduler isn't the cause, and the language isn't either.

**Timing consistency**

This part follows the method of QNX and Hailo's white paper *QNX for Deterministic Physical AI Workloads*, at a much
smaller scale. Each language gets 10 separate runs of 300 frames, alternating Python and C# so both see the same
thermal drift.

- **Threads and priority:** one TFLite thread, launched with `on -p 200f -C 2` (SCHED_FIFO 200, pinned to CPU 2). QNX
  8 locks all memory, which stands in for the paper's `mlockall`.
- **Run-to-run:** the spread (σ) of each run's average FPS across the 10 runs.
- **Per-frame:** each run's frame-time σ, averaged over the runs.

| metric | Python | C# on QCLR Mono | |
|--------|--------|-----------------|---|
| mean FPS (1 thread) | **10.09** | 9.39 | Python 7% faster (resize) |
| run-to-run FPS σ | 0.032 | **0.014** | C# 2.3× tighter |
| per-frame σ, whole frame | 160 µs | **75 µs** | C# 2.1× tighter |
| per-frame σ, invoke only | 132 µs | **63 µs** | C# 2.1× tighter |
| per-frame σ, pre | 45 µs | **28 µs** | |
| per-frame σ, post | 6.2 µs | **0.33 µs** | |
| frame p99 − p50 (mean over runs) | 0.34 ms | **0.21 ms** | |
| worst frame / mean frame | 99.8 / 99.1 ms | 107.2 / 106.5 ms | both under 1% over the mean |
| per-run frame σ range | 83 – 285 µs | 65 – 113 µs | |
| first result after start | 811 ± 3 ms | **483 ± 9 ms** | |

The most interesting row is invoke. It runs the same C++ code in both languages, yet its time varies twice as much
under Python. A test of the obvious suspect, memory allocation, ruled it out (6 runs × 300 frames for each
configuration, same setup):

| configuration | invoke σ | frame σ | frame p99 − p50 | GCs per run |
|---------------|----------|---------|-----------------|-------------|
| Python, as the codelab writes it | 174 µs | 197 µs | 0.46 ms | – |
| Python, `--prealloc` (input array reused, frame not copied) | 149 µs | 162 µs | 0.38 ms | – |
| C#, allocation-free loop | 71 µs | 76 µs | 0.22 ms | 0 |
| C#, `--alloc 1` (new frame copy and input array each frame) | **64 µs** | **916 µs** | **3.46 ms** | 26 |

- **Allocation isn't what disturbs invoke in Python.** Preallocating barely changes Python's invoke σ: its per-run
  σ ranges from 58 to 314 µs in both modes.
- **It doesn't in C# either.** Giving C# Python's allocation pattern leaves its invoke σ at 64 µs. The cost lands on
  C#'s own side instead, as 26 gen-0 collections per run: frame jitter goes up 12×.
- **So the C# figures depend on allocation-free code.** QCLR's analyzer can enforce that: QCLR2010 checks
  `[Allocates]` marks.
- **Why invoke varies more under Python is still open.** What is measured is that it does, run after run, under
  identical OS settings.

On average Python is faster here, but C#'s frame times are the more predictable, as long as the loop doesn't
allocate. That predictability is the property the white paper counts as most important for physical AI.

## What the numbers say

- **Inference costs the same in both.** It is two thirds or more of each frame, and both languages run the same C++
  code for it. Python's codelab spends nearly all its time inside C libraries (TFLite, Pillow, numpy), so Python's own
  overhead is small.
- **Pillow's resize beats the C# one.**
  - The codelab calls `resize()` with no filter, which in Pillow 7 and later means bicubic.
  - Pillow does it in tuned C with integer arithmetic, in 12.0 ms. `Resample.cs` applies the same weights in float
    with `Vector128`, which Mono accelerates on the Pi's Cortex-A72, in 19.4 ms.
  - That makes the C# frame about 14% slower when idle.
  - (A bilinear version went from 25.2 ms as plain loops, to 17.3 ms with pointers, to 13.8 ms with `Vector128`. Mono's
    JIT needs that help; CoreCLR's would need less.)
- **C# is faster where it runs its own code.**
  - Reading out the 1001 scores and picking the best is 7× faster.
  - The first result arrives in about half the time, because Python spends 665–715 ms importing numpy, Pillow and
    TFLite.
  - No garbage collection runs in the timed loop: the loop allocates nothing.
- **Latency under load depends on priority, not language.** Both collapse about 10× at default priority. Both
  recover most of it at FIFO 20. C# keeps its resize gap there too.
- **The XNNPACK delegate matters most.**
  - Python's `tflite_runtime` adds it on its own; TFLite's C API doesn't.
  - Without it, C# took 87.6 ms per invoke.
  - QNX's package has no header for the delegate's options. QClr.TFLite (once `TfLite.cs` here) passes them as a
    blob and checks that the thread count took.
- **ONNX Runtime is slower on QNX.**
  - QNX's ONNX Runtime 1.24.4 is built with the CPU provider only. Asking for XNNPACK fails with "not supported in
    this build".
  - From C#, its MobileNet v2 (`mobilenetv2-12.onnx`) invokes in 54.4 ms, against 39.5 ms for TFLite with XNNPACK.
  - QNX's `python3-onnxruntime` package lacks its native module (`onnxruntime_pybind11_state`), so it can't be
    imported.

## Running it

The target needs QNX's Python and TFLite packages. Our images have no `apk`, so the QCLR repository's
`tools/py_qnx_stage.py` stages them into `/data/qclr-py`:

- **Packages:** 148, from repo.oss.qnx.com, each checked against QNX's signing key.
- **Two libraries from QNX Software Center:** Python needs `libepoll.so.1` and `libeventfd.so.1`, which no repository
  has. They come from Software Center's `com.qnx.qnx800.target.notify_fd` package.
- **Loopback volume:** the files go on a loopback volume, because the Pi's `/data` has too few inodes.

The C# half loads the same `libtensorflow-lite.so`. `TfliteBench.csproj` points `LD_LIBRARY_PATH` at it.

Python on the target needs its library path and home set. After a reboot, run `py_qnx_stage.py --mount-only` first,
to mount the volume again. In the target's shell:

```sh
P=/data/qclr-py/usr; export LD_LIBRARY_PATH=$P/lib PYTHONHOME=$P
```

1. Put `bench.py`, the model, the labels and the codelab's test photo in `/data/qclr-py/bench`. Their sources are
   listed in [the codelab](https://qnx.github.io/codelabs/mobilenet-tflite-qnx/index.html#2), step 3.
   - The folder is on the volume because `/data` itself has no inodes left.
   - Staging again wipes the volume, so copy them again afterwards.
2. Make the frame:

   ```sh
   $P/bin/python3 bench.py --make-frame test.jpg frame.rgb
   ```

3. Run the Python half:

   ```sh
   $P/bin/python3 bench.py --model mobilenet_v2.tflite --labels labels.txt --frame frame.rgb [--rt-priority 20]
   ```

4. Run the C# half from this folder, against a target whose `qclr-run` targets entry is the Pi:

   ```sh
   dotnet run -c Release -- --model /data/qclr-py/bench/mobilenet_v2.tflite --labels /data/qclr-py/bench/labels.txt --frame /data/qclr-py/bench/frame.rgb [--rt-priority 20]
   ```
