# qclr-examples

Example programs for [QCLR](https://github.com/allisterb/qclr), .NET on [QNX 8](https://qnx.software/en/software/products-and-solutions/qnx-software-development-platform) for memory-safe time-critical applications.
Each is an SDK-style project built with [QClr.Sdk](https://www.nuget.org/packages/QClr.Sdk). QCLR provides .NET support for QNX in 3 tiers:


| Tier | Target Framework | Description |
|---|---|---|
| 0 | `netrt1.0` | C# ahead-of-time compiled to `x86_64` and `aarch64` native code. No heap allocation, no garbage collection, no managed .NET runtime. Intended for realtime application requirements.|
| 1 | `netnano1.0`| A port of the [nanoCLR .NET runtime](https://github.com/allisterb/nf-interpreter/tree/qclr) to QNX together with an incremental garbage collector, providing a subset of the standard .NET runtime library. Intended for .NET processes that require more complete .NET runtime library support than Tier 0 but need better latency guarantees than the standard .NET runtime.|
| 2 | `net10.0`| A port of the [Mono .NET runtime](https://github.com/allisterb/runtime/tree/qclr/src/mono) for .NET code and NuGet packages that target the full .NET 10 framework on QNX. |

Example solutions consist of .NET processes in one or more tiers, communicating through sealed shared memory and signals. 

| Example | Target Framework | What it shows |
|---|---|
| [`usb/Webcam`](usb/Webcam) | `netrt1.0`| A USB webcam (UVC, e.g. a Logitech C270) streamed by a Tier 0 program through QNX's libusbdi alone: no camera stack, no GC, no heap in the loop, no unsafe code |
| [`vision/CameraFeed`](vision/CameraFeed) | `netrt1.0`|The real-time half of a hybrid vision pipeline: A Tier 0 program publishes webcam frames into sealed shared memory and rings a Tier 2 (Mono) classifier |
| [`drivers/Ov5647`](drivers/Ov5647) | `netrt1.0`| A driver for the OV5647 camera sensor on the Raspberry Pi 4, over libc (power, I2C, chip ID, registers) |
| [`sensors/Ultrasonic`](sensors/Ultrasonic) | The PiCar-X's ultrasonic distance sensor on a Raspberry Pi 4: the echo timed by polling the GPIO registers against the CPU cycle counter at real-time priority |

All four are Tier 0 programs (`netrt1.0`): C# compiled ahead of time into QNX executables for x86_64 and aarch64.

## Requirements

- The .NET 10 SDK, on Windows or Linux (x64).
- A licensed QNX SDP 8.0, which links Tier 0 programs. Give its folder in one of three ways:
  - `QNX_HOST` and `QNX_TARGET`, set by the SDP's `qnxsdp-env` script;
  - `-p:QClrQnxSdp=<SDP folder>` on each `dotnet` command;
  - a `QClrQnxSdp` environment variable, which MSBuild reads as the property. This also covers builds from Visual
    Studio or VS Code. In PowerShell, for example:
    `[Environment]::SetEnvironmentVariable('QClrQnxSdp', 'C:\qnx800', 'User')`, then open a new terminal or IDE.

  Without one, a Tier 0 build stops with QCLR1061.

QClr.Sdk, the QCLR libraries the examples use (QClr.Usb, QClr.Qnx, QClr.PiHw.Framebuffer, QClr.TFLite) and Microsoft's
ahead-of-time compiler for your host come from nuget.org at the first build. No QCLR checkout is needed.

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
