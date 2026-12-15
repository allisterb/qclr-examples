# OV5647 camera sensor (Raspberry Pi 4, QNX 8)

A driver for the OmniVision OV5647, the 5 MP sensor on the original Raspberry Pi camera, its Arducam clones and the
SunFounder PiCar-X's camera, written as a **Tier 0** QCLR program: C# compiled ahead of time into a static QNX
executable with no GC, no heap and no exceptions, talking to the hardware through libc (`QClr.Rt.Qnx.Libc`).

**Step 1 (this program):** power, I2C, chip ID, software reset and register access. No images yet: those need the
sensor's streaming set-up and the Pi's CSI-2 receiver.

## What it does

| Piece | File | How |
|---|---|---|
| Camera power | `FirmwareMailbox.cs` | The connector's Power Enable (CAM_IO0, pin 11) is line 5 of the Pi 4 firmware's GPIO expander, firmware GPIO 133, reachable only through the VideoCore property mailbox. The sensor is silent at I2C until it's high. |
| Pin set-up | `GpioFunctions.cs` | The camera's I2C is BSC0 on GPIO 44/45 (alt1). GPIO 0/1 are BSC0 too (alt0), so they become inputs while the program runs. |
| I2C | `I2cBus.cs` | QNX's I2C resource manager (`/dev/i2c0`) through `devctl` (`DCMD_I2C_SEND`, `DCMD_I2C_SENDRECV`). |
| The sensor | `Ov5647Sensor.cs` | Address 0x36, 16-bit register addresses: wait for it after power-up, read/write registers, chip ID (0x300A-B = 0x5647), revision (0x302A), software reset (0x0103). |
| Command line | `Program.cs` | Puts back everything it changed (power, pin functions) on exit; SIGHUP, SIGINT, SIGQUIT, SIGPIPE and SIGTERM wait until it has (QClr.Rt's `StopSignals`). |

## Build

With the .NET 10 SDK and a licensed QNX SDP 8.0 (`QNX_HOST` and `QNX_TARGET` set by its `qnxsdp-env` script, or
`-p:QClrQnxSdp=<SDP folder>`). QClr.Sdk and Microsoft's ahead-of-time compiler come from nuget.org at the first build:

```powershell
dotnet build drivers/Ov5647/Ov5647.csproj
```

The Pi's executable is `bin/Debug/netrt1.0/qnx/aarch64/Ov5647` (about 85 KB).

## Run (on the Pi, as root)

The bus-0 I2C driver must be running. It's in the Raspberry Pi 4 BSP:

```sh
i2c-bcm2711 -p0xfe205000 --b100000 --u0 &
./Ov5647                      # probe
./Ov5647 read 0x300a 2        # registers 0x300A-0x300B
./Ov5647 write 0x5000 0x06    # write one register and read it back (lost at the power-off that follows)
```

Seen on a Pi 4 with an Arducam OV5647 board:

```
Power Enable (firmware GPIO 133): 0 -> 1
sensor answered at 0x36 after ... us
chip ID (0x300A): 5647, OV5647
revision (0x302A): b1
software reset done
chip ID (0x300A): 5647, OV5647
```

If the camera was already powered when it starts, something else may be using it: the probe then skips the reset and
`write` is refused.

Exit codes: 0 ok, 1 usage, 2 set-up failed (root? `/dev/i2c0`?), 3 no sensor at 0x36 (the cable: power the Pi down
before reseating it, the connector isn't hot-pluggable), 4 not an OV5647, 5 I2C error, 6 power couldn't be switched
back off, 7 the camera was in use.

## Notes

- On the Pi 4 this I2C bus also reaches the display connector, so a display's chips may answer on it too.
- Register values for streaming will come from public sources written up in our own words. The OV5647 datasheet
  circulating online is an OmniVision confidential document, and Linux's driver is GPL-2.0: read for understanding
  only, never copied.
