using System;
using System.Drawing;
using System.Windows.Forms;

namespace PluginSynode
{
    /// <summary>
    /// Lightweight owner-drawn progress bar in the Synode colours (the native ProgressBar ignores
    /// colours when visual styles are enabled). Determinate mode fills Value/100 of the track;
    /// marquee mode (Value &lt; 0) moves a blue segment continuously across the track.
    /// </summary>
    internal sealed class SynodeProgressBar : Control
    {
        private static readonly Color TrackColor = Color.FromArgb(0xE5, 0xE7, 0xEB);
        private static readonly Color FillColor = Color.FromArgb(0x25, 0x63, 0xEB);

        /// <summary>Marquee segment width as a fraction of the track width.</summary>
        private const float MarqueeSegmentRatio = 0.3f;

        /// <summary>Marquee speed: fraction of the track travelled per second.</summary>
        private const float MarqueeSpeed = 0.8f;

        private const int MarqueeIntervalMs = 15;

        private readonly Timer _marqueeTimer = new Timer { Interval = MarqueeIntervalMs };
        private readonly DateTime _marqueeStart = DateTime.UtcNow;
        private int _value = -1;

        /// <summary>Displayed fill (0-100) in determinate mode; it eases towards <see cref="Value"/> so the bar grows smoothly.</summary>
        private float _shown;

        public SynodeProgressBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            _marqueeTimer.Tick += (sender, e) => OnTick();
            _marqueeTimer.Start();
        }

        /// <summary>Progress 0-100, or a negative value for the indeterminate (marquee) animation.</summary>
        public int Value
        {
            get { return _value; }
            set
            {
                int clamped = value < 0 ? -1 : Math.Min(100, value);
                if (clamped == _value)
                {
                    return;
                }
                if (_value < 0)
                {
                    _shown = 0;
                }
                else if (clamped < _shown)
                {
                    _shown = Math.Max(0, clamped);
                }
                _value = clamped;
                _marqueeTimer.Enabled = true;
                Invalidate();
            }
        }

        private void OnTick()
        {
            if (_value >= 0)
            {
                // Ease the fill towards the real value; stop the timer once it is reached.
                float step = Math.Max(0.5f, (_value - _shown) * 0.2f);
                _shown = Math.Min(_value, _shown + step);
                if (_shown >= _value)
                {
                    _marqueeTimer.Enabled = false;
                }
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle bounds = ClientRectangle;
            using (var track = new SolidBrush(TrackColor))
            using (var fill = new SolidBrush(FillColor))
            {
                e.Graphics.FillRectangle(track, bounds);
                if (_value >= 0)
                {
                    e.Graphics.FillRectangle(fill, bounds.X, bounds.Y, bounds.Width * _shown / 100f, bounds.Height);
                    return;
                }

                // The segment enters from the left edge and leaves on the right, then starts again.
                float segment = bounds.Width * MarqueeSegmentRatio;
                float travel = bounds.Width + segment;
                double seconds = (DateTime.UtcNow - _marqueeStart).TotalSeconds;
                float position = (float)(seconds * MarqueeSpeed * bounds.Width % travel) - segment;
                e.Graphics.SetClip(bounds);
                e.Graphics.FillRectangle(fill, bounds.X + position, bounds.Y, segment, bounds.Height);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _marqueeTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
