"""The Python half of a C#-vs-Python MobileNet v2 benchmark on QNX (Program.cs is the C# half).

It follows QNX's codelab (qnx.github.io/codelabs/mobilenet-tflite-qnx, classify.py and benchmark.py): tflite_runtime's
Interpreter with num_threads, Pillow to resize, numpy to scale, one warm-up. It times the same steps per frame as the C#
program, on the same raw 640x480 RGB frame:
  pre    Image.frombytes + resize((224, 224)) + float32 / 255 + batch axis (resize with no filter, as the codelab
         calls it, is BICUBIC for RGB in Pillow 7 and later; Resample.cs uses the same weights)
  set    interpreter.set_tensor
  invoke interpreter.invoke
  post   interpreter.get_tensor + argmax
and prints one RESULT line of JSON with p50/p90/p99/max/mean per step (percentile = sorted value at floor(n*p/100)).

Usage: python3 bench.py --model PATH --labels PATH --frame PATH [--width 640] [--height 480] [--frames 300]
                        [--warmup 5] [--threads 4] [--rt-priority N] [--deadline-ms 66.667]
                        [--engine tflite|ort [--provider CPU|XNNPACK] [--list-providers]]
       python3 bench.py --make-frame IMAGE OUT [--width 640] [--height 480]   (the raw RGB frame both halves read)
"""
import time
T0 = time.perf_counter_ns()
import argparse, json, os, sys  # noqa: E402
import numpy as np  # noqa: E402
from PIL import Image  # noqa: E402
if "--engine" in sys.argv and sys.argv[sys.argv.index("--engine") + 1] == "ort":
    import onnxruntime as ort  # noqa: E402
else:
    import tflite_runtime.interpreter as tflite  # noqa: E402
T_IMPORTED = time.perf_counter_ns()
MEAN = np.array([0.485, 0.456, 0.406], dtype=np.float32)  # ImageNet's, for the ONNX model zoo's mobilenetv2-12
STD = np.array([0.229, 0.224, 0.225], dtype=np.float32)


def stats(ns):
    """p50/p90/p99/max/mean and std (population, in µs) in ms, as Program.cs's Stats."""
    ms = sorted(v / 1e6 for v in ns)
    p = lambda q: ms[min(len(ms) - 1, len(ms) * q // 100)]  # noqa: E731
    mean = sum(ms) / len(ms)
    std_us = (sum((v - mean) ** 2 for v in ms) / len(ms)) ** 0.5 * 1000
    return {"p50": round(p(50), 3), "p90": round(p(90), 3), "p99": round(p(99), 3), "max": round(ms[-1], 3),
            "mean": round(mean, 3), "std_us": round(std_us, 2)}


def read_frame(a):
    with open(a.frame, "rb") as f:
        frame = f.read()
    if len(frame) != a.width * a.height * 3:
        sys.exit(f"frame is {len(frame)} bytes, not {a.width}x{a.height}x3")
    return frame


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--model"); ap.add_argument("--labels"); ap.add_argument("--frame")
    ap.add_argument("--width", type=int, default=640); ap.add_argument("--height", type=int, default=480)
    ap.add_argument("--frames", type=int, default=300); ap.add_argument("--warmup", type=int, default=5)
    ap.add_argument("--threads", type=int, default=4)
    ap.add_argument("--make-frame", nargs=2, metavar=("IMAGE", "OUT"))
    ap.add_argument("--engine", choices=("tflite", "ort"), default="tflite")
    ap.add_argument("--provider", default="CPU", help="ort: CPU or XNNPACK")
    ap.add_argument("--list-providers", action="store_true")
    ap.add_argument("--rt-priority", type=int, default=0, help="SCHED_FIFO at this priority before loading (0: leave as is)")
    ap.add_argument("--prealloc", action="store_true",
                    help="reuse the input array and don't copy the frame (tests allocation's effect on timing)")
    ap.add_argument("--deadline-ms", type=float, default=1000 / 15, help="count frames slower than this (default 15 fps)")
    a = ap.parse_args()
    if a.rt_priority:
        os.sched_setscheduler(0, os.SCHED_FIFO, os.sched_param(a.rt_priority))
    if a.list_providers:
        if a.engine != "ort":
            sys.exit("--list-providers needs --engine ort")
        print("available providers:", ort.get_available_providers())
        return 0
    if a.engine == "ort":
        return run_ort(a)
    if a.make_frame:
        img = Image.open(a.make_frame[0]).convert("RGB").resize((a.width, a.height))
        with open(a.make_frame[1], "wb") as f:
            f.write(img.tobytes())
        print(f"wrote {a.make_frame[1]}: {a.width}x{a.height} RGB")
        return 0

    with open(a.labels) as f:
        labels = [l.strip() for l in f]
    frame = read_frame(a)

    t_load = time.perf_counter_ns()
    interp = tflite.Interpreter(model_path=a.model, num_threads=a.threads)
    interp.allocate_tensors()
    load_ms = (time.perf_counter_ns() - t_load) / 1e6
    inp = interp.get_input_details()[0]
    out = interp.get_output_details()[0]
    h, w = int(inp["shape"][1]), int(inp["shape"][2])

    times = [[], [], [], []]
    best, scores, first_ms = 0, None, 0.0
    buf = np.empty((1, h, w, 3), dtype=np.float32)  # --prealloc: the input tensor, reused
    for f in range(-a.warmup, a.frames):
        a0 = time.perf_counter_ns()
        if a.prealloc:
            # no copy of the frame (frombuffer shares it) and no new float array; Pillow's resize still makes its
            # output image (it has no out parameter), and asarray a uint8 view of it
            img = Image.frombuffer("RGB", (a.width, a.height), frame, "raw", "RGB", 0, 1).resize((w, h))
            np.divide(np.asarray(img), 255.0, out=buf[0], casting="unsafe")
            data = buf
        else:
            img = Image.frombytes("RGB", (a.width, a.height), frame).resize((w, h))
            data = np.expand_dims(np.asarray(img, dtype=np.float32) / 255.0, 0)
        a1 = time.perf_counter_ns()
        interp.set_tensor(inp["index"], data)
        a2 = time.perf_counter_ns()
        interp.invoke()
        a3 = time.perf_counter_ns()
        scores = interp.get_tensor(out["index"])[0]
        best = int(np.argmax(scores))
        a4 = time.perf_counter_ns()
        if f == -a.warmup:
            first_ms = (a4 - T0) / 1e6
        if f < 0:
            continue
        for s, d in enumerate((a1 - a0, a2 - a1, a3 - a2, a4 - a3)):
            times[s].append(d)

    total = [sum(x) for x in zip(*times)]
    result = {"lang": "python", "runtime": "python " + sys.version.split()[0], "frames": a.frames,
              "threads": a.threads, "label": labels[best], "score": round(float(scores[best]), 4),
              "prealloc": a.prealloc, "policy": os.sched_getscheduler(0), "priority": os.sched_getparam(0).sched_priority,
              "misses": sum(1 for t in total if t / 1e6 > a.deadline_ms), "deadline_ms": round(a.deadline_ms, 3),
              "import_ms": round((T_IMPORTED - T0) / 1e6, 3), "load_ms": round(load_ms, 3),
              "first_result_ms": round(first_ms, 3),
              **{n: stats(t) for n, t in zip(("pre", "set", "invoke", "post"), times)}, "total": stats(total)}
    print(f"top: {labels[best]} {scores[best]:.3f}")
    print("RESULT " + json.dumps(result))
    return 0


def run_ort(a):
    """The same frame through ONNX Runtime and the ONNX model zoo's mobilenetv2-12 (NCHW, ImageNet mean/std, 1000
    classes: labels.txt's line i + 1). set is building the input dict; invoke is session.run; post is argmax."""
    with open(a.labels) as f:
        labels = [l.strip() for l in f][1:]
    frame = read_frame(a)
    t_load = time.perf_counter_ns()
    so = ort.SessionOptions()
    so.intra_op_num_threads = a.threads
    providers = ([("XnnpackExecutionProvider", {"intra_op_num_threads": a.threads})] if a.provider == "XNNPACK" else []) \
        + ["CPUExecutionProvider"]
    if a.provider == "XNNPACK":
        so.intra_op_num_threads = 1  # ORT's advice with XNNPACK: its own pool does the work
    sess = ort.InferenceSession(a.model, so, providers=providers)
    load_ms = (time.perf_counter_ns() - t_load) / 1e6
    name = sess.get_inputs()[0].name
    times = [[], [], [], []]
    best, scores, first_ms = 0, None, 0.0
    for f in range(-a.warmup, a.frames):
        a0 = time.perf_counter_ns()
        img = Image.frombytes("RGB", (a.width, a.height), frame).resize((224, 224))
        data = ((np.asarray(img, dtype=np.float32) / 255.0 - MEAN) / STD).transpose(2, 0, 1)[np.newaxis]
        data = np.ascontiguousarray(data)
        a1 = time.perf_counter_ns()
        feed = {name: data}
        a2 = time.perf_counter_ns()
        scores = sess.run(None, feed)[0][0]
        a3 = time.perf_counter_ns()
        best = int(np.argmax(scores))
        a4 = time.perf_counter_ns()
        if f == -a.warmup:
            first_ms = (a4 - T0) / 1e6
        if f < 0:
            continue
        for s, d in enumerate((a1 - a0, a2 - a1, a3 - a2, a4 - a3)):
            times[s].append(d)
    total = [sum(x) for x in zip(*times)]
    result = {"lang": "python", "engine": "ort", "provider": sess.get_providers()[0], "runtime": "python " + sys.version.split()[0],
              "frames": a.frames, "threads": a.threads, "label": labels[best], "logit": round(float(scores[best]), 3),
              "import_ms": round((T_IMPORTED - T0) / 1e6, 3), "load_ms": round(load_ms, 3), "first_result_ms": round(first_ms, 3),
              **{n: stats(t) for n, t in zip(("pre", "set", "invoke", "post"), times)}, "total": stats(total)}
    print(f"top: {labels[best]} {scores[best]:.3f}")
    print("RESULT " + json.dumps(result))
    return 0


if __name__ == "__main__":
    sys.exit(main())
