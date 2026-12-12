# qclr-examples

Example programs for [QCLR](https://github.com/allisterb/qclr), C# on [QNX 8](https://qnx.software/en/software/products-and-solutions/qnx-software-development-platform).
Each is an SDK-style project on [QClr.Sdk](https://www.nuget.org/packages/QClr.Sdk) from nuget.org.

| Example | What it shows |
|---|---|
| [`usb/Webcam`](usb/Webcam) | A USB webcam (UVC, e.g. a Logitech C270) streamed by a Tier 0 program through QNX's libusbdi alone: no camera stack, no GC, no heap in the loop, no unsafe code |
| [`vision/CameraFeed`](vision/CameraFeed) | The real-time half of a hybrid vision pipeline: Tier 0 publishes webcam frames into sealed shared memory and rings a Tier 2 (Mono) classifier |
| [`drivers/Ov5647`](drivers/Ov5647) | A driver for the OV5647 camera sensor on the Raspberry Pi 4, over libc (power, I2C, chip ID, registers) |
| [`sensors/Ultrasonic`](sensors/Ultrasonic) | The PiCar-X's ultrasonic distance sensor on a Raspberry Pi 4: the echo timed by polling the GPIO registers against the CPU cycle counter at real-time priority |

All four are Tier 0 programs (`netrt1.0`): C# compiled ahead of time into QNX executables for x86_64 and aarch64.

## Requirements

- The .NET 10 SDK, on Windows or Linux (x64).
- A licensed QNX SDP 8.0: `QNX_HOST` and `QNX_TARGET` set by its `qnxsdp-env` script, or `-p:QClrQnxSdp=<SDP folder>`.
- For `usb/Webcam` and `vision/CameraFeed`: the QCLR repository, with this one at `ext/qclr-examples` (its submodule).
  They use `QClr.Usb` from `src/QClr.Usb`, which isn't published yet; set `QClrUsbDir` to use another copy.

QClr.Sdk and Microsoft's ahead-of-time compiler for your host come from nuget.org at the first build.

## Build and run

```powershell
dotnet build usb/Webcam/Webcam.csproj
```

```powershell
dotnet run --project usb/Webcam
```

`dotnet run` deploys the program to your default QCLR target over SSH and streams its output; add a target first with
the [QCLR Toolkit](https://marketplace.visualstudio.com/items?itemName=AllisterBeharry.qclr-toolkit)'s "QCLR: Add Target",
or with `qclr-run` as [QClr.Sdk's README](https://www.nuget.org/packages/QClr.Sdk) shows. Webcam on a Raspberry Pi 4
with a Logitech C270 prints, for example:

```
streaming 320x240 @ 15: alt 5, 800 bytes per packet, 153600 bytes per frame
frames 100, 14 fps, frame age mean 96 us max 164 us, dropped 0, overruns 0, bus losses 0, urbs 1167, errored packets 0
```

## Licence

MIT. QNX is a trademark of BlackBerry Limited; QCLR is not affiliated with or endorsed by BlackBerry or QNX.
