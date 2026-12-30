using DFRobot.MicrowaveRadar;
using GHIElectronics.TinyCLR.Drivers.BasicGraphics;
using GHIElectronics.TinyCLR.Drivers.SolomonSystech.SSD1306;
using System;
using System.Threading;

namespace HumanRadar
{
    /// <summary>
    /// Animated UI for a 128x64 1bpp SSD1306 OLED.
    /// Runs on its own thread and polls the radar module state (thread-safe, no work in UART callbacks).
    /// </summary>
    internal class RadarDisplay
    {
        public enum BootState { Configuring, Ready, Failed }

        const int W = 128, H = 64;
        const uint On = 1, Off = 0;
        const int FrameMs = 60;          // ~15 fps
        const int CharW = 6;             // built-in font: 5px + 1px spacing

        // Radar scope
        const int Cx = 27, Cy = 37, R = 25;
        // Right panel
        const int Px = 58, PanelW = W - Px;
        const int AlertMs = 1200;

        // sin(0..90) in 6 degree steps, scaled x1000
        static readonly int[] SinTable = { 0, 105, 208, 309, 407, 500, 588, 669, 743, 809, 866, 914, 951, 978, 995, 1000 };

        readonly SSD1306Controller _display;
        readonly BasicGraphics _g;
        readonly MicrowaveRadarModule _sensor;
        readonly Random _rnd = new Random();

        volatile int _bootState = (int)BootState.Configuring;
        string _bootMessage = "Configuring";
        long _bootDoneMs;

        public string RangeText { get; set; } = "9m";

        // Animation / stats state (UI thread only)
        long _startMs;
        int _frame;
        int _sweep;                       // degrees
        bool _lastPresent;
        long _alertStartMs = -AlertMs;
        long _stateSinceMs;
        int _hits;
        int _blipAngle, _blipDist;
        readonly bool[] _history = new bool[PanelW - 2];
        int _historyHead;
        long _lastHistoryMs;
        int _clipMinY = 0, _clipMaxX = W, _clipMaxY = H;

        public RadarDisplay(SSD1306Controller display, MicrowaveRadarModule sensor)
        {
            _display = display;
            _sensor = sensor;
            _g = new BasicGraphics(W, H, ColorFormat.OneBpp);
        }

        public void Start()
        {
            _startMs = MicrowaveRadarModule.millis();
            _stateSinceMs = _startMs;
            new Thread(Loop).Start();
        }

        public void SetBootResult(bool ok)
        {
            _bootMessage = ok ? "Sensor ready" : "Config failed";
            _bootDoneMs = MicrowaveRadarModule.millis();
            _bootState = (int)(ok ? BootState.Ready : BootState.Failed);
        }

        void Loop()
        {
            while (true)
            {
                var now = MicrowaveRadarModule.millis();
                _g.Clear();

                var splash = _bootState == (int)BootState.Configuring
                    || now - _bootDoneMs < (_bootState == (int)BootState.Failed ? 2500 : 900);

                if (splash)
                    DrawSplash(now);
                else
                    DrawMain(now);

                _display.DrawBufferNative(_g.Buffer);
                _frame++;

                var elapsed = MicrowaveRadarModule.millis() - now;
                if (elapsed < FrameMs)
                    Thread.Sleep((int)(FrameMs - elapsed));
            }
        }

        // ---------------------------------------------------------------- Splash

        void DrawSplash(long now)
        {
            var t = (int)(now - _startMs);

            // Expanding ripples from behind the logo (kept above the status area)
            _clipMaxY = 39;
            for (int i = 0; i < 3; i++)
            {
                var r = ((t / 25) + i * 22) % 66;
                Circle(64, 22, r, i == 0 ? 1 : 2);
            }
            _clipMaxY = H;

            // Title slides in from the top during the first 400ms
            var titleY = t < 400 ? -10 + (t * 22 / 400) : 12;
            FillRect(20, titleY - 2, 88, 12, Off);
            CenterText("HUMAN RADAR", titleY, On);
            FillRect(26, 27, 76, 10, Off);
            CenterText("24GHz mmWave", 28, On);

            // Status + progress
            if (_bootState == (int)BootState.Configuring)
            {
                var dots = (_frame / 5) % 4;
                var msg = _bootMessage;
                for (int i = 0; i < dots; i++) msg += ".";
                Text(msg, (W - _bootMessage.Length * CharW) / 2, 42, On);

                // Indeterminate bouncing bar
                Rect(14, 54, 100, 7, On);
                var pos = (_frame * 4) % 152;
                if (pos > 76) pos = 152 - pos;
                FillRect(16 + pos, 56, 20, 3, On);
            }
            else
            {
                var failed = _bootState == (int)BootState.Failed;
                if (!failed || (_frame / 4) % 2 == 0)
                    CenterText(_bootMessage, 42, On);
                Rect(14, 54, 100, 7, On);
                var p = (int)(now - _bootDoneMs) * 96 / 900;
                FillRect(16, 56, p > 96 ? 96 : p, 3, On);
            }
        }

        // ------------------------------------------------------------------ Main

        void DrawMain(long now)
        {
            var online = _sensor.IsOnline();
            var present = online && _sensor.IsPresent;

            if (present != _lastPresent)
            {
                _lastPresent = present;
                _stateSinceMs = now;
                if (present)
                {
                    _hits++;
                    _alertStartMs = now;
                    NewBlip();
                }
            }

            if (now - _lastHistoryMs >= 1000)
            {
                _lastHistoryMs = now;
                _history[_historyHead] = present;
                _historyHead = (_historyHead + 1) % _history.Length;
            }

            DrawStatusBar(now, online);
            DrawScope(now, online, present);
            DrawPanel(now, online, present);
        }

        void DrawStatusBar(long now, bool online)
        {
            Text("RADAR", 0, 0, On);
            Text(RangeText, 34, 0, On);

            // Live indicator: blinking dot when frames arrive, "X" when offline
            if (online)
            {
                if ((_frame / 8) % 2 == 0) FillRect(80, 2, 4, 4, On);
                else Rect(80, 2, 4, 4, On);
            }
            else if ((_frame / 4) % 2 == 0)
            {
                Line(80, 1, 85, 6, On, 1);
                Line(85, 1, 80, 6, On, 1);
            }

            var up = FormatTime(now - _startMs);
            Text(up, W - up.Length * CharW, 0, On);
            Line(0, 9, W - 1, 9, On, 1);
        }

        void DrawScope(long now, bool online, bool present)
        {
            _clipMinY = 10;
            _clipMaxX = Px - 4;

            // Range rings + crosshair
            Circle(Cx, Cy, R, 1);
            Circle(Cx, Cy, R * 2 / 3, 3);
            Circle(Cx, Cy, R / 3, 3);
            Line(Cx - R, Cy, Cx + R, Cy, On, 3);
            Line(Cx, Cy - R, Cx, Cy + R, On, 3);

            if (online)
            {
                // Sweep with fading (dotted) trail
                _sweep = (_sweep + 12) % 360;
                SweepLine(_sweep, R, 1);
                SweepLine(_sweep - 6, R - 2, 2);
                SweepLine(_sweep - 12, R - 4, 3);
                SweepLine(_sweep - 18, R - 6, 4);

                if (present)
                {
                    // Blip with pulsing ring, drifts a little every revolution
                    if (_sweep == 0) DriftBlip();
                    var bx = Cx + Cos(_blipAngle) * _blipDist / 1000;
                    var by = Cy - Sin(_blipAngle) * _blipDist / 1000;
                    FillRect(bx - 1, by - 1, 3, 3, On);
                    Circle(bx, by, 2 + (_frame % 6), 1);
                }
            }
            else
            {
                // Offline: slow flashing center
                if ((_frame / 6) % 2 == 0) Circle(Cx, Cy, 3, 1);
            }

            // Alert shockwave on new detection
            var a = (int)(now - _alertStartMs);
            if (a < AlertMs)
            {
                var r1 = a * (R + 10) / AlertMs;
                Circle(Cx, Cy, r1, 1);
                if (r1 > 8) Circle(Cx, Cy, r1 - 8, 2);
            }

            _clipMinY = 0;
            _clipMaxX = W;
            Line(Px - 3, 11, Px - 3, H - 1, On, 2);
        }

        void DrawPanel(long now, bool online, bool present)
        {
            // Status badge
            const int bx = Px + 1, by = 12, bw = PanelW - 2, bh = 18;
            var a = (int)(now - _alertStartMs);
            var alerting = a < AlertMs;

            if (!online)
            {
                Rect(bx, by, bw, bh, On);
                if ((_frame / 5) % 2 == 0)
                    Text("NO SIGNAL", bx + (bw - 9 * CharW) / 2, by + 5, On);
            }
            else if (present)
            {
                // Flash during alert, then solid inverted badge
                var inverted = !alerting || (a / 150) % 2 == 0;
                if (inverted) FillRect(bx, by, bw, bh, On);
                else Rect(bx, by, bw, bh, On);
                TextScaled("HUMAN", bx + (bw - 5 * CharW * 2) / 2 + 1, by + 1, inverted ? Off : On, 2);
            }
            else
            {
                Rect(bx, by, bw, bh, On);
                TextScaled("CLEAR", bx + (bw - 5 * CharW * 2) / 2 + 1, by + 1, On, 2);
            }

            // Stats
            var since = FormatTime(now - _stateSinceMs);
            Text(present ? "Dur" : "Idle", Px + 1, 33, On);
            Text(since, W - since.Length * CharW, 33, On);

            var hits = _hits.ToString();
            Text("Hits", Px + 1, 42, On);
            Text(hits, W - hits.Length * CharW, 42, On);

            // Presence history (1 sample/second, newest on the right)
            const int gy = 52, gh = 11;
            Rect(Px, gy, PanelW, gh + 1, On);
            var n = _history.Length;
            for (int i = 0; i < n; i++)
            {
                var v = _history[(_historyHead + i) % n];
                var x = Px + 1 + i;
                if (v) Line(x, gy + 2, x, gy + gh - 1, On, 1);
                else if (i % 2 == 0) Pixel(x, gy + gh - 1, On);
            }
        }

        // ------------------------------------------------------------- Helpers

        void NewBlip()
        {
            _blipAngle = _rnd.Next(60) * 6;
            _blipDist = R * (350 + _rnd.Next(500));
        }

        void DriftBlip()
        {
            _blipAngle = (_blipAngle + 360 + (_rnd.Next(5) - 2) * 6) % 360;
            var d = _blipDist + (_rnd.Next(5) - 2) * R * 40;
            var min = R * 300;
            var max = R * 850;
            _blipDist = d < min ? min : (d > max ? max : d);
        }

        void SweepLine(int angle, int length, int stride)
        {
            angle = ((angle % 360) + 360) % 360;
            var x = Cx + Cos(angle) * length / 1000;
            var y = Cy - Sin(angle) * length / 1000;
            Line(Cx, Cy, x, y, On, stride);
        }

        static int Sin(int deg)
        {
            deg = ((deg % 360) + 360) % 360;
            deg -= deg % 6;
            if (deg <= 90) return SinTable[deg / 6];
            if (deg <= 180) return SinTable[(180 - deg) / 6];
            if (deg <= 270) return -SinTable[(deg - 180) / 6];
            return -SinTable[(360 - deg) / 6];
        }

        static int Cos(int deg) => Sin(deg + 90);

        static string FormatTime(long ms)
        {
            var s = (int)(ms / 1000);
            var m = s / 60;
            if (m >= 100)
                return (m / 60) + "h" + Strings.PadZeroLeft(m % 60, 2);
            return Strings.PadZeroLeft(m, 2) + ":" + Strings.PadZeroLeft(s % 60, 2);
        }

        void Pixel(int x, int y, uint color)
        {
            if (x < 0 || y < _clipMinY || x >= _clipMaxX || y >= _clipMaxY) return;
            _g.SetPixel(x, y, color);
        }

        // Bresenham line; stride > 1 draws a dotted line
        void Line(int x0, int y0, int x1, int y1, uint color, int stride)
        {
            int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
            int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
            int err = dx + dy, i = 0;
            while (true)
            {
                if (i++ % stride == 0) Pixel(x0, y0, color);
                if (x0 == x1 && y0 == y1) break;
                var e2 = 2 * err;
                if (e2 >= dy) { err += dy; x0 += sx; }
                if (e2 <= dx) { err += dx; y0 += sy; }
            }
        }

        // Midpoint circle; stride > 1 draws a dotted circle
        void Circle(int cx, int cy, int r, int stride)
        {
            if (r <= 0) { Pixel(cx, cy, On); return; }
            int x = r, y = 0, err = 1 - r, i = 0;
            while (x >= y)
            {
                if (i++ % stride == 0)
                {
                    Pixel(cx + x, cy + y, On); Pixel(cx - x, cy + y, On);
                    Pixel(cx + x, cy - y, On); Pixel(cx - x, cy - y, On);
                    Pixel(cx + y, cy + x, On); Pixel(cx - y, cy + x, On);
                    Pixel(cx + y, cy - x, On); Pixel(cx - y, cy - x, On);
                }
                y++;
                if (err < 0) err += 2 * y + 1;
                else { x--; err += 2 * (y - x) + 1; }
            }
        }

        void Rect(int x, int y, int w, int h, uint color)
        {
            Line(x, y, x + w - 1, y, color, 1);
            Line(x, y + h - 1, x + w - 1, y + h - 1, color, 1);
            Line(x, y, x, y + h - 1, color, 1);
            Line(x + w - 1, y, x + w - 1, y + h - 1, color, 1);
        }

        void FillRect(int x, int y, int w, int h, uint color)
        {
            for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                    Pixel(x + i, y + j, color);
        }

        void Text(string s, int x, int y, uint color)
        {
            if (y < 0 || y > H - 8) return;
            _g.DrawString(s, color, x, y);
        }

        void TextScaled(string s, int x, int y, uint color, int scale)
        {
            _g.DrawString(s, color, x, y, scale, scale);
        }

        void CenterText(string s, int y, uint color)
        {
            Text(s, (W - s.Length * CharW) / 2, y, color);
        }
    }
}
