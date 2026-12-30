# HumanDetector

TinyCLR driver for the **DFRobot mmWave Radar - 24GHz Human Presence Detection Sensor (9 Meters)** (SEN0395), plus a sample app with an animated UI on an SSD1306 128x64 OLED.

## Hardware

| Part | Connection |
|------|------------|
| GHI SC13048 board, TinyCLR OS **3.0.4.1000** | - |
| DFRobot SEN0395 mmWave radar | UART1, 115200 8N1. Power it from **5V** (4.5-6V). |
| SSD1306 128x64 OLED | I2C1 |

## Solution layout

- `src/DFRobot.MicrowaveRadar` contains the sensor driver (`MicrowaveRadarModule`).
- `src/HumanRadar` contains the sample app (`Program.cs`) and the animated OLED UI (`RadarDisplay.cs`).
- `tools/TinyFlash` is a command-line tool that builds, deploys and monitors the app. It uses the libraries from the locally installed TinyCLR Config.

## Driver

```csharp
var sensor = new MicrowaveRadarModule(SC13048.UartPort.Uart1)
{
    ConfirmFrames = 2,      // consecutive "present" frames needed to confirm presence
    ReleaseDelayMs = 3000,  // presence is held this long after the last "present" frame
};
sensor.PresenceChanged += (s, present) => Debug.WriteLine(present ? "Human detected" : "Area clear");
sensor.Configure(9, 7);     // range in meters (0-9), sensitivity (0-9)

while (true)
{
    Thread.Sleep(1000);
    sensor.Maintain();      // watchdog: restarts the sensor if it stops sending frames
}
```

- The sensor sends `$JYBSS,<0|1>, , , *` frames at 1 Hz. The first field means presence (0 or 1). It is **not** a person count.
- Frames are reassembled from the UART stream line by line. Corrupted frames are dropped.
- `PresenceChanged` fires on the filtered state. `HumanDetected` fires on every raw frame; set `HitOnlyWhenHumanIsPresent` to get only frames that report presence.
- `IsPresent`, `RawPresent`, `FrameCount` and `IsOnline()` expose the current state.
- `Configure` stops the sensor, sets the range and sensitivity, enables auto start, saves the configuration and starts the sensor again. It uses the newer firmware commands (`setRange`, `saveConfig`). If those are rejected, it falls back to the legacy ones (`detRangeCfg`, `saveCfg ...`).
- `sendCommand` waits for `Done` and retries when the sensor answers `Error` or times out.

## OLED UI

- A splash screen with ripple animation and a progress bar is shown while the sensor is being configured.
- A rotating radar sweep with a fading trail. A blip and a shockwave appear when a person is detected. The blip is only decorative, because the sensor does not report position.
- A status badge: `CLEAR`, a flashing `HUMAN`, or `NO SIGNAL`.
- How long the current state has lasted, the number of detections, uptime, and a presence history graph covering about 60 seconds.

## Build & deploy

```powershell
# one-time: build the tool (requires TinyCLR Config to be installed)
dotnet build tools/TinyFlash -c Release
$tf = "tools/TinyFlash/bin/Release/net48/TinyFlash.exe"

& $tf restore src/DFRobot.MicrowaveRadar/DFRobot.MicrowaveRadar.csproj
& $tf restore src/HumanRadar/HumanRadar.csproj
& $tf run src/HumanRadar/HumanRadar.csproj --for:60   # build, deploy, reboot and show debug output
& $tf monitor                                          # watch debug output only
```

Every 10 seconds the app logs a line like `frames=.. raw=.. present=.. online=..` for diagnostics.

## Troubleshooting

- **The OLED shows `NO SIGNAL` or `frames` stops increasing.** The sensor firmware can reset itself (it prints `main.c line:232 / reset system`) and come back stopped. `Maintain()` restarts it automatically. If resets keep happening, check that the sensor gets a stable 5V supply.
- **`raw` stays 0 while someone is in front of the sensor.** Check the supply voltage. Point the antenna at the target (the beam is about 100° x 40°), mount the sensor firmly, and make sure the person is within the configured range.
