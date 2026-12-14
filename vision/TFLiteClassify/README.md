# TFLiteClassify

Classifies one image with a TensorFlow Lite model on QNX, from C# on QCLR's Mono runtime. It uses QClr.TFLite, which
calls QNX's own `libtensorflow-lite.so` (the `tflite-runtime` 2.21 package) with the XNNPACK delegate.

```
TFLiteClassify --model PATH --labels PATH (--ppm PATH | --rgb PATH --width W --height H)
               [--top 5] [--threads 4] [--no-xnnpack] [--runs 1]
```

- **Images:** a binary PPM (P6, 8-bit) or raw RGB bytes. There's no JPEG or PNG decoder, so convert on a PC first, for
  example `magick photo.jpg frame.ppm`. The image is resized to the model's input with bilinear filtering.
- **Models:** image classifiers with a `[1,H,W,3]` input. A float model gets each channel scaled to 0..1, as QNX's
  MobileNet codelab does. A uint8 model gets the bytes unchanged, and an int8 model gets them minus 128. Quantized
  scores are printed dequantized.
- **Labels:** one name per line, in the model's order.

## Running it

TFLite must be on the target:
- If QNX's `tflite-runtime` package is installed (for example as part of Python's `python3-tflite-runtime`), its
  libraries are in `/usr/lib` and nothing else is needed.
- Otherwise stage it with the QCLR repository's `tools/tflite_qnx_stage.py` and pass its folder:

```
dotnet run -p:QClrTFLiteLib=/data/qclr-tflite/usr/lib -- --model /data/models/mobilenet_v2.tflite --labels /data/models/labels.txt --ppm /data/models/frame.ppm
```

QClr.TFLite isn't published yet, so this project takes it from the QCLR checkout around this repository (set
`QClrTFLiteDir` to use another).

## Example output

MobileNet v2 on a 640×480 frame, on QNX 8 in a QEMU x86_64 guest:

```
TFLite 2.19.0; input Float32 [1,224,224,3] -> MobilenetV2/Predictions/Reshape_1 Float32 [1,1001]; image 640x480 -> 224x224
    0.3585    842  sweatshirt
    0.1009    611  jersey
    0.0195    863  torch
    0.0150    806  soccer ball
    0.0136    814  spatula
first invoke 18.4 ms; mean of the next 4: 11.2 ms
```

QNX's 2.21.0 build reports its version as 2.19.0.
