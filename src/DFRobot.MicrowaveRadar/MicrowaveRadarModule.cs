using GHIElectronics.TinyCLR.Devices.Uart;
using GHIElectronics.TinyCLR.Pins;
using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace DFRobot.MicrowaveRadar
{
    /// <summary>
    /// Driver for DFRobot mmWave Radar 24GHz (SEN0395).
    /// The sensor streams "$JYBSS,&lt;0|1&gt;, , , *" frames where the first field is presence (not a person count).
    /// Raw frames are filtered (confirm + hold time) to avoid flicker / false triggers.
    /// </summary>
    public class MicrowaveRadarModule
    {
        /// <summary>Raised for every frame. HumanCount is the raw presence value (0 or 1).</summary>
        public delegate void HumanDetectedHandler(object sender, int HumanCount);
        public event HumanDetectedHandler HumanDetected;

        /// <summary>Raised only when the filtered presence state changes.</summary>
        public delegate void PresenceChangedHandler(object sender, bool isPresent);
        public event PresenceChangedHandler PresenceChanged;

        /// <summary>When true, HumanDetected is raised only for frames reporting presence.</summary>
        public bool HitOnlyWhenHumanIsPresent { get; set; } = false;

        /// <summary>Consecutive "present" frames required before presence is confirmed.</summary>
        public int ConfirmFrames { get; set; } = 2;

        /// <summary>Presence is kept this long after the last "present" frame before it is released.</summary>
        public int ReleaseDelayMs { get; set; } = 3000;

        /// <summary>Filtered presence state.</summary>
        public bool IsPresent { get; private set; }

        /// <summary>Last raw value reported by the sensor.</summary>
        public bool RawPresent { get; private set; }

        /// <summary>Total number of valid frames received.</summary>
        public long FrameCount { get; private set; }

        private const int ResponseNone = 0;
        private const int ResponseDone = 1;
        private const int ResponseError = 2;

        private readonly UartController _ser;
        private readonly byte[] _rxBuffer = new byte[256];
        private readonly byte[] _lineBuffer = new byte[128];
        private int _lineLength;
        private readonly object _lock = new object();

        private readonly ManualResetEvent _responseEvent = new ManualResetEvent(false);
        private int _response = ResponseNone;

        private int _presentStreak;
        private long _lastPresentMs;
        private long _lastFrameMs = -1;
        private bool _configured;
        private long _lastRestartMs;

        public MicrowaveRadarModule(string Uart = SC13048.UartPort.Uart1)
        {
            var uart = UartController.FromName(Uart);

            var uartSetting = new UartSetting()
            {
                BaudRate = 115200,
                DataBits = 8,
                Parity = UartParity.None,
                StopBits = UartStopBitCount.One,
                Handshaking = UartHandshake.None,
            };
            uart.SetActiveSettings(uartSetting);
            uart.DataReceived += uart_DataReceived;
            uart.Enable();
            _ser = uart;
        }

        public bool begin()
        {
            return _ser != null;
        }

        /// <summary>True when frames have been received within the given window.</summary>
        public bool IsOnline(int timeoutMs = 3000)
        {
            var last = _lastFrameMs;
            return last >= 0 && millis() - last < timeoutMs;
        }

        public static long millis()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        void uart_DataReceived(UartController sender, GHIElectronics.TinyCLR.Devices.Uart.DataReceivedEventArgs e)
        {
            lock (_lock)
            {
                int available;
                while ((available = _ser.BytesToRead) > 0)
                {
                    var toRead = available > _rxBuffer.Length ? _rxBuffer.Length : available;
                    var read = _ser.Read(_rxBuffer, 0, toRead);
                    if (read <= 0)
                        break;

                    for (int i = 0; i < read; i++)
                    {
                        var b = _rxBuffer[i];
                        if (b == '\n')
                        {
                            FlushLine();
                        }
                        else if (b != '\r')
                        {
                            if (_lineLength >= _lineBuffer.Length)
                                _lineLength = 0; // overflow: drop garbage line
                            _lineBuffer[_lineLength++] = b;
                        }
                    }
                }
            }
        }

        void FlushLine()
        {
            if (_lineLength == 0)
                return;
            string line;
            try
            {
                line = Encoding.UTF8.GetString(_lineBuffer, 0, _lineLength);
            }
            catch
            {
                line = null;
            }
            _lineLength = 0;
            if (line != null)
                ProcessMessage(line.Trim());
        }

        void ProcessMessage(string Data)
        {
            var idx = Data.IndexOf("$JYBSS,");
            if (idx > -1)
            {
                ProcessFrame(Data.Substring(idx + 7));
                return;
            }

            Debug.WriteLine(Data);
            if (Data.IndexOf("Done") > -1)
            {
                SignalResponse(ResponseDone);
            }
            else if (Data.IndexOf("Error") > -1)
            {
                SignalResponse(ResponseError);
            }
            else if (Data.IndexOf("save cfg complete") > -1)
            {
                Debug.WriteLine("Config saved.");
            }
        }

        void ProcessFrame(string payload)
        {
            var comma = payload.IndexOf(',');
            var field = (comma > -1 ? payload.Substring(0, comma) : payload).Trim();
            if (field != "0" && field != "1")
                return; // corrupted frame

            var now = millis();
            var raw = field == "1";
            RawPresent = raw;
            FrameCount++;
            _lastFrameMs = now;

            if (raw)
            {
                _presentStreak++;
                _lastPresentMs = now;
            }
            else
            {
                _presentStreak = 0;
            }

            var filtered = IsPresent;
            if (!IsPresent && _presentStreak >= ConfirmFrames)
                filtered = true;
            else if (IsPresent && !raw && now - _lastPresentMs >= ReleaseDelayMs)
                filtered = false;

            if (filtered != IsPresent)
            {
                IsPresent = filtered;
                PresenceChanged?.Invoke(this, filtered);
            }

            if (!HitOnlyWhenHumanIsPresent || raw)
                HumanDetected?.Invoke(this, raw ? 1 : 0);
        }

        void SignalResponse(int response)
        {
            _response = response;
            _responseEvent.Set();
        }

        /// <summary>Sends a command and waits for "Done". Retries on timeout or error.</summary>
        public bool sendCommand(string COM, int timeoutMs = 1000, int retries = 3)
        {
            var bytes = Encoding.UTF8.GetBytes(COM + "\r\n");
            for (int attempt = 0; attempt < retries; attempt++)
            {
                _response = ResponseNone;
                _responseEvent.Reset();
                _ser.Write(bytes);

                if (_responseEvent.WaitOne(timeoutMs, false))
                {
                    if (_response == ResponseDone)
                    {
                        Debug.WriteLine(COM + " -> Done");
                        return true;
                    }
                    // A garbled command (first byte lost while the sensor streams) also returns Error
                    Debug.WriteLine(COM + " -> Error");
                }
                Thread.Sleep(50);
            }
            Debug.WriteLine(COM + " -> Failed");
            return false;
        }

        /// <summary>Stops the sensor, applies range (meters) and sensitivity (0-9, -1 to skip), saves and restarts.</summary>
        public bool Configure(double rangeMeters, int sensitivity = -1)
        {
            if (rangeMeters < 0) rangeMeters = 0;
            if (rangeMeters > 9) rangeMeters = 9;

            // Flush whatever is in the sensor's CLI line buffer so the first command is not garbled
            _ser.Write(Encoding.UTF8.GetBytes("\r\n"));
            Thread.Sleep(100);

            sendCommand("sensorStop", 1000, 2); // replies Error when already stopped
            Thread.Sleep(100);

            var ok = SetRangeInternal(rangeMeters);
            if (sensitivity >= 0)
            {
                if (sensitivity > 9) sensitivity = 9;
                ok &= sendCommand("setSensitivity " + sensitivity);
            }

            // Start automatically after power-up / internal reset (ignored if unsupported)
            sendCommand("sensorCfgStart 1", 1000, 1);

            // Newer firmware uses saveConfig, legacy firmware uses saveCfg with magic keys
            if (!sendCommand("saveConfig", 1000, 1))
                ok &= sendCommand("saveCfg 0x45670123 0xCDEF89AB 0x956128C6 0xDF54AC89");

            ok &= sendCommand("sensorStart");
            _configured = true;
            _lastRestartMs = millis();
            return ok;
        }

        /// <summary>
        /// Watchdog: the sensor firmware may reset itself and come back stopped, so no frames arrive.
        /// Call periodically; restarts the sensor when no frames were received for a while.
        /// Returns true when a restart was attempted.
        /// </summary>
        public bool Maintain(int offlineTimeoutMs = 3000)
        {
            if (!_configured || IsOnline(offlineTimeoutMs))
                return false;
            var now = millis();
            if (now - _lastRestartMs < offlineTimeoutMs)
                return false;
            _lastRestartMs = now;
            Debug.WriteLine("No frames from sensor, restarting it");
            _ser.Write(Encoding.UTF8.GetBytes("\r\n"));
            Thread.Sleep(50);
            sendCommand("sensorStart", 1000, 2);
            return true;
        }

        bool SetRangeInternal(double rangeMeters)
        {
            // Newer firmware: meters
            if (sendCommand("setRange 0 " + FormatMeters(rangeMeters), 1000, 1))
                return true;
            // Legacy firmware: units of 15cm
            return sendCommand("detRangeCfg -1 0 " + (int)(rangeMeters / 0.15));
        }

        static string FormatMeters(double meters)
        {
            var tenths = (int)(meters * 10 + 0.5);
            var whole = tenths / 10;
            var frac = tenths % 10;
            return frac == 0 ? whole.ToString() : whole + "." + frac;
        }

        public void detRangeCfg(int distance)
        {
            Configure(distance);
        }

        public void setSensitivity(int sensitivity)
        {
            sendCommand("sensorStop");
            sendCommand("setSensitivity " + sensitivity);
            if (!sendCommand("saveConfig", 1000, 1))
                sendCommand("saveCfg 0x45670123 0xCDEF89AB 0x956128C6 0xDF54AC89");
            sendCommand("sensorStart");
        }
    }
}
