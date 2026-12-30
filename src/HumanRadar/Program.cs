using DFRobot.MicrowaveRadar;
using GHIElectronics.TinyCLR.Devices.I2c;
using GHIElectronics.TinyCLR.Drivers.SolomonSystech.SSD1306;
using GHIElectronics.TinyCLR.Pins;
using System.Diagnostics;
using System.Threading;

namespace HumanRadar
{
    internal class Program
    {
        const int RangeMeters = 9;      // sensing distance, up to 9m
        const int Sensitivity = 7;      // 0-9, higher = more sensitive

        static void Main()
        {
            var settings = SSD1306Controller.GetConnectionSettings();
            var controller = I2cController.FromName(SC13048.I2cBus.I2c1);
            var device = controller.GetDevice(settings);
            var display = new SSD1306Controller(device);

            var sensor = new MicrowaveRadarModule(SC13048.UartPort.Uart1)
            {
                ConfirmFrames = 2,      // ignore single-frame false triggers
                ReleaseDelayMs = 3000,  // keep presence briefly to avoid flicker when someone sits still
            };
            sensor.PresenceChanged += (s, present) =>
                Debug.WriteLine(present ? "Human detected" : "Area clear");

            var ui = new RadarDisplay(display, sensor) { RangeText = RangeMeters + "m" };
            ui.Start();

            var ok = sensor.Configure(RangeMeters, Sensitivity);
            ui.SetBootResult(ok);

            // Watchdog (sensor firmware can reset itself and come back stopped) + diagnostics heartbeat
            for (var tick = 1; ; tick++)
            {
                Thread.Sleep(1000);
                sensor.Maintain();
                if (tick % 10 == 0)
                    Debug.WriteLine("frames=" + sensor.FrameCount + " raw=" + (sensor.RawPresent ? 1 : 0)
                        + " present=" + (sensor.IsPresent ? 1 : 0) + " online=" + (sensor.IsOnline() ? 1 : 0));
            }
        }
    }
}
