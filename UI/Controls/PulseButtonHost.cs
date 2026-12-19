using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace KerkenezCalendar.UI.Controls
{
    /// <summary>
    /// Flicker-free host panel that reserves DPI-scaled halo padding around a Button
    /// and renders subtle expanding echo rings outside the button box to draw attention
    /// without shifting layout or disturbing the user.
    /// </summary>
    public class PulseButtonHost : DoubleBufferedPanel
    {
        private const int WaveDurationMs = 1350;
        private const int TickIntervalMs = 33; // ~30 FPS

        private readonly Button _innerButton;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly Stopwatch _stopwatch = new Stopwatch();
        private readonly float _scale;
        private readonly int _haloPad;

        private int _totalWaves = 3;
        private bool _isPulsing;

        public Button InnerButton => _innerButton;
        public int HaloPadding => _haloPad;
        public Color AccentColor { get; set; } = Color.FromArgb(0, 120, 215);

        public PulseButtonHost(Button innerButton, float scale)
        {
            _innerButton = innerButton ?? throw new ArgumentNullException(nameof(innerButton));
            _scale = scale > 0.1f ? scale : 1f;
            _haloPad = Math.Max(6, (int)Math.Ceiling(8f * _scale));

            this.BackColor = Color.Transparent;
            this.Padding = new Padding(_haloPad);
            this.AutoSize = true;
            this.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            this.Margin = new Padding(0);

            _innerButton.Margin = new Padding(0);
            _innerButton.Dock = DockStyle.Fill;

            this.Controls.Add(_innerButton);

            _timer = new System.Windows.Forms.Timer { Interval = TickIntervalMs };
            _timer.Tick += OnAnimationTick;

            _innerButton.MouseEnter += (s, e) => StopPulse();
            _innerButton.Click += (s, e) => StopPulse();
            this.VisibleChanged += (s, e) =>
            {
                if (!this.Visible) StopPulse();
            };

            SyncPreferredSize();
            _innerButton.SizeChanged += (s, e) => SyncPreferredSize();
            _innerButton.TextChanged += (s, e) => SyncPreferredSize();
        }

        private void SyncPreferredSize()
        {
            if (this.IsDisposed || _innerButton.IsDisposed) return;

            Size btnSize = _innerButton.AutoSize
                ? _innerButton.GetPreferredSize(Size.Empty)
                : _innerButton.Size;

            if (btnSize.Width < 1) btnSize.Width = _innerButton.Width;
            if (btnSize.Height < 1) btnSize.Height = _innerButton.Height;

            Size target = new Size(btnSize.Width + (_haloPad * 2), btnSize.Height + (_haloPad * 2));
            if (this.MinimumSize != target)
            {
                this.MinimumSize = target;
            }
            if (this.Size != target)
            {
                this.Size = target;
            }
        }

        public void StartPulse(int waves = 3)
        {
            if (this.IsDisposed || waves <= 0) return;

            _totalWaves = waves;
            _isPulsing = true;
            _stopwatch.Restart();
            if (!_timer.Enabled)
            {
                _timer.Start();
            }
            Invalidate();
        }

        public void StopPulse()
        {
            if (!_isPulsing && !_timer.Enabled) return;

            _isPulsing = false;
            _timer.Stop();
            _stopwatch.Stop();
            if (!this.IsDisposed)
            {
                Invalidate();
            }
        }

        private void OnAnimationTick(object? sender, EventArgs e)
        {
            if (!_isPulsing || this.IsDisposed || !this.Visible)
            {
                StopPulse();
                return;
            }

            long totalDurationMs = (long)_totalWaves * WaveDurationMs;
            if (_stopwatch.ElapsedMilliseconds >= totalDurationMs)
            {
                StopPulse();
                return;
            }

            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);

            if (!_isPulsing) return;

            long elapsed = _stopwatch.ElapsedMilliseconds;
            if (elapsed >= (long)_totalWaves * WaveDurationMs) return;

            float t = (elapsed % WaveDurationMs) / (float)WaveDurationMs;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Rectangle btnRect = _innerButton.Bounds;
            if (btnRect.Width <= 2 || btnRect.Height <= 2) return;

            int baseRadius = Math.Max(3, (int)Math.Round(4f * _scale));

            // 1. Soft edge glow flush with the button border
            int glowAlpha = ClampAlpha(65f * (float)Math.Sin(Math.PI * t));
            if (glowAlpha > 0)
            {
                Rectangle glowRect = new Rectangle(btnRect.X - 1, btnRect.Y - 1, btnRect.Width + 1, btnRect.Height + 1);
                using var glowPen = new Pen(Color.FromArgb(glowAlpha, AccentColor), Math.Max(1f, 1.25f * _scale));
                g.DrawRoundedRectangle(glowPen, glowRect, baseRadius);
            }

            // 2. Primary expanding echo ring (cubic ease-out)
            float ease1 = 1f - MathF.Pow(1f - t, 3f);
            float expand1 = 1f + ease1 * (6f * _scale);
            int alpha1 = ClampAlpha(115f * (float)Math.Sin(Math.PI * t) * (1f - 0.35f * t));
            if (alpha1 > 0)
            {
                DrawEchoRing(g, btnRect, expand1, baseRadius, alpha1, 1.6f * _scale);
            }

            // 3. Trailing secondary echo ring
            if (t > 0.26f)
            {
                float t2 = (t - 0.26f) / 0.74f;
                float ease2 = 1f - MathF.Pow(1f - t2, 3f);
                float expand2 = 1f + ease2 * (4.5f * _scale);
                int alpha2 = ClampAlpha(60f * (float)Math.Sin(Math.PI * t2) * (1f - 0.35f * t2));
                if (alpha2 > 0)
                {
                    DrawEchoRing(g, btnRect, expand2, baseRadius, alpha2, 1.2f * _scale);
                }
            }
        }

        private void DrawEchoRing(Graphics g, Rectangle btnRect, float expand, int baseRadius, int alpha, float penWidth)
        {
            int pad = (int)Math.Round(expand);
            Rectangle ringRect = Rectangle.Inflate(btnRect, pad, pad);
            // Keep inside client bounds to avoid clipped right/bottom stroke
            ringRect.Width = Math.Min(ringRect.Width, this.ClientSize.Width - ringRect.X - 1);
            ringRect.Height = Math.Min(ringRect.Height, this.ClientSize.Height - ringRect.Y - 1);
            if (ringRect.X < 0) { ringRect.Width += ringRect.X; ringRect.X = 0; }
            if (ringRect.Y < 0) { ringRect.Height += ringRect.Y; ringRect.Y = 0; }
            if (ringRect.Width <= 4 || ringRect.Height <= 4) return;

            int radius = Math.Min(baseRadius + pad, Math.Min(ringRect.Width, ringRect.Height) / 2);
            using var pen = new Pen(Color.FromArgb(alpha, AccentColor), Math.Max(1f, penWidth));
            g.DrawRoundedRectangle(pen, ringRect, radius);
        }

        private static int ClampAlpha(float value)
        {
            if (value <= 0f) return 0;
            if (value >= 255f) return 255;
            return (int)Math.Round(value);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _isPulsing = false;
                _timer.Stop();
                _timer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
