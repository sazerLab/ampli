using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Ampli.UI
{
    /// <summary>Base común del dial y los deslizadores: valor, teclado, rueda, imán en el 100 % y accesibilidad.</summary>
    public abstract class LevelControl : FrameworkElement
    {
        private float level = 1f, max = 5f, peak, shownPeak;
        private bool muted, keyboardFocus;
        private int lastEdit;

        public event Action<float> LevelChanged;

        protected LevelControl()
        {
            Focusable = true;
            FocusVisualStyle = null;
            Cursor = Cursors.Hand;
        }

        public float Level { get { return level; } }

        public float Max
        {
            get { return max; }
            set { if (max != value) { max = value; InvalidateVisual(); } }
        }

        public bool Muted
        {
            get { return muted; }
            set { if (muted != value) { muted = value; InvalidateVisual(); } }
        }

        protected float ShownPeak { get { return shownPeak; } }
        protected bool ShowFocus { get { return keyboardFocus; } }
        protected Brush ActiveBrush(float at) { return muted ? Theme.Ink3Brush : Theme.LevelBrush(at); }

        /// <summary>Valor que llega del sistema; se ignora mientras el usuario está moviendo el control.</summary>
        public void Sync(float value)
        {
            if (IsMouseCaptured || Environment.TickCount - lastEdit < 400) return;
            if (Math.Abs(value - level) < 0.002f) return;
            level = value;
            InvalidateVisual();
        }

        /// <summary>Medidor con subida inmediata y caída suave.</summary>
        public void SetPeak(float value)
        {
            float m = Theme.Meter(value);
            peak = m > peak ? m : Math.Max(m, peak - 0.035f);
            if (Math.Abs(peak - shownPeak) < 0.004f) return;
            shownPeak = peak;
            InvalidateVisual();
        }

        public void Edit(float value, bool snap)
        {
            value = Math.Max(0f, Math.Min(max, value));
            if (snap && max > 1f && Math.Abs(Theme.ToPosition(value, max) - Theme.ToPosition(1f, max)) < 0.015f) value = 1f;
            value = (float)Math.Round(value, 2);
            lastEdit = Environment.TickCount;
            if (value == level) return;
            float old = level;
            level = value;
            InvalidateVisual();
            if (LevelChanged != null) LevelChanged(value);
            AutomationPeer p = UIElementAutomationPeer.FromElement(this);
            if (p != null) p.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, old * 100.0, value * 100.0);
        }

        private void Nudge(float step)
        {
            // Los pasos caen en múltiplos redondos y se detienen en el 100 %.
            float next = level + step;
            if ((level < 0.999f && next > 1f) || (level > 1.001f && next < 1f)) next = 1f;
            Edit(next, false);
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.Shift) return;   // Mayús + rueda desplaza la mesa
            Nudge((e.Delta > 0 ? 1 : -1) * (level > 1f || (level == 1f && e.Delta > 0) ? 0.1f : 0.05f));
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            float s = level > 1f ? 0.1f : 0.05f;
            switch (e.Key)
            {
                case Key.Up: case Key.Right: Nudge(level >= 1f ? 0.1f : 0.05f); break;
                case Key.Down: case Key.Left: Nudge(-s); break;
                case Key.PageUp: Nudge(0.5f); break;
                case Key.PageDown: Nudge(-0.5f); break;
                case Key.Home: Edit(0f, false); break;
                case Key.End: Edit(max, false); break;
                default: return;
            }
            e.Handled = true;
        }

        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            keyboardFocus = InputManager.Current.MostRecentInputDevice is KeyboardDevice;
            InvalidateVisual();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { keyboardFocus = false; InvalidateVisual(); }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            Focus();
            if (e.ClickCount == 2) { Edit(1f, false); e.Handled = true; return; }
            CaptureMouse();
            BeginDrag(e.GetPosition(this));
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e) { if (IsMouseCaptured) Drag(e.GetPosition(this)); }
        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { if (IsMouseCaptured) ReleaseMouseCapture(); }

        protected abstract void BeginDrag(Point p);
        protected abstract void Drag(Point p);

        protected override AutomationPeer OnCreateAutomationPeer() { return new Peer(this); }

        private sealed class Peer : FrameworkElementAutomationPeer, IRangeValueProvider
        {
            private readonly LevelControl owner;
            public Peer(LevelControl o) : base(o) { owner = o; }
            protected override AutomationControlType GetAutomationControlTypeCore() { return AutomationControlType.Slider; }
            protected override string GetClassNameCore() { return owner.GetType().Name; }
            public override object GetPattern(PatternInterface p) { return p == PatternInterface.RangeValue ? this : base.GetPattern(p); }
            public bool IsReadOnly { get { return !owner.IsEnabled; } }
            public double LargeChange { get { return 50; } }
            public double SmallChange { get { return 5; } }
            public double Maximum { get { return owner.max * 100; } }
            public double Minimum { get { return 0; } }
            public double Value { get { return Math.Round(owner.level * 100.0); } }
            public void SetValue(double value) { owner.Edit((float)(value / 100.0), false); }
        }
    }

    /// <summary>Dial principal: arco de color según potencia, corona de LEDs con el nivel real y mando central.</summary>
    public sealed class Dial : LevelControl
    {
        private const double StartAngle = 135, Sweep = 270;
        private const int ArcSegments = 90, Leds = 45;
        private Geometry[] segments;
        private Pen[] trackPens, valuePens;
        private Size builtFor;
        private double cx, cy, radius;
        private bool angular;
        private double startY;
        private float startPos, reduction = 1f;

        public float Reduction
        {
            set
            {
                float r = value < reduction ? value : reduction + (value - reduction) * 0.08f;
                if (Math.Abs(r - reduction) > 0.002f) { reduction = r; InvalidateVisual(); }
            }
        }

        private static Point On(double cx, double cy, double r, double angle)
        {
            double a = angle * Math.PI / 180;
            return new Point(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
        }

        private void Build(Size size)
        {
            builtFor = size;
            radius = Math.Min(size.Width / 2 - 26, (size.Height - 26) / 1.80);
            cx = size.Width / 2;
            cy = radius + 24;
            segments = new Geometry[ArcSegments];
            trackPens = new Pen[ArcSegments];
            valuePens = new Pen[ArcSegments];
            for (int i = 0; i < ArcSegments; i++)
            {
                double a0 = StartAngle + Sweep * i / ArcSegments, a1 = StartAngle + Sweep * (i + 1) / ArcSegments + (i < ArcSegments - 1 ? 0.35 : 0);
                StreamGeometry g = new StreamGeometry();
                using (StreamGeometryContext c = g.Open())
                {
                    c.BeginFigure(On(cx, cy, radius, a0), false, false);
                    c.ArcTo(On(cx, cy, radius, a1), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
                }
                g.Freeze();
                segments[i] = g;
                bool end = i == 0 || i == ArcSegments - 1;
                float at = Theme.ToLevel((i + 0.5f) / ArcSegments, Max);
                trackPens[i] = MakePen(Theme.Ink2Brush, end);
                valuePens[i] = MakePen(Theme.LevelBrush(at), end);
            }
        }

        private static Pen MakePen(Brush b, bool round)
        {
            Pen p = new Pen(b, 11);
            if (round) { p.StartLineCap = PenLineCap.Round; p.EndLineCap = PenLineCap.Round; }
            p.Freeze();
            return p;
        }

        protected override void OnRender(DrawingContext dc)
        {
            Size size = new Size(ActualWidth, ActualHeight);
            if (size.Width < 80 || size.Height < 80) return;
            if (segments == null || builtFor != size) Build(size);
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(size));

            float pos = Theme.ToPosition(Level, Max);
            int lit = (int)Math.Round(pos * ArcSegments);
            for (int i = 0; i < ArcSegments; i++) dc.DrawGeometry(null, i < lit && !Muted ? valuePens[i] : trackPens[i], segments[i]);

            // Escala
            foreach (int mark in new int[] { 0, 50, 100, 200, 300, 400, 500 })
            {
                float p = Theme.ToPosition(mark / 100f, Max);
                double a = StartAngle + Sweep * p;
                bool on = Level * 100 + 0.5f >= mark && !Muted;
                FormattedText t = Theme.Text(this, mark.ToString(), mark == 100 ? Theme.DigitBold : Theme.DigitFace, 12, on ? Theme.TextBrush : Theme.DimBrush);
                Point q = On(cx, cy, radius + 19, a);
                dc.DrawText(t, new Point(q.X - t.Width / 2, q.Y - t.Height / 2));
            }

            // Corona de LEDs con lo que suena de verdad
            double ledR = radius - 17;
            int on2 = Muted ? 0 : (int)Math.Round(ShownPeak * Leds);
            for (int i = 0; i < Leds; i++)
            {
                double a = StartAngle + Sweep * (i + 0.5) / Leds;
                Brush b = Theme.Ink2Brush;
                if (i < on2) b = i < Leds * 0.75 ? Theme.MintBrush : (i < Leds * 0.94 ? Theme.AmberBrush : Theme.CoralBrush);
                dc.DrawEllipse(b, null, On(cx, cy, ledR, a), 2.3, 2.3);
            }

            // Mando
            double knob = radius - 32;
            LinearGradientBrush face = new LinearGradientBrush(Color.FromRgb(0x30, 0x36, 0x4A), Color.FromRgb(0x1F, 0x23, 0x30), 90);
            face.Freeze();
            Pen rim = new Pen(ShowFocus ? Theme.TextBrush : Theme.Ink3Brush, ShowFocus ? 2 : 1);
            rim.Freeze();
            dc.DrawEllipse(face, rim, new Point(cx, cy), knob, knob);
            double va = StartAngle + Sweep * pos;
            Pen needle = new Pen(ActiveBrush(Level), 5);
            needle.StartLineCap = PenLineCap.Round; needle.EndLineCap = PenLineCap.Round;
            needle.Freeze();
            dc.DrawLine(needle, On(cx, cy, knob - 9, va), On(cx, cy, knob - 21, va));

            // Lectura
            Brush main = Muted ? Theme.DimBrush : Theme.TextBrush;
            FormattedText number = Theme.Text(this, Math.Round(Level * 100).ToString(), Theme.DigitFace, 50, main);
            FormattedText unit = Theme.Text(this, "%", Theme.DigitFace, 20, Theme.DimBrush);
            double total = number.Width + 4 + unit.Width, x = cx - total / 2, y = cy - number.Height / 2 - 8;
            dc.DrawText(number, new Point(x, y));
            dc.DrawText(unit, new Point(x + number.Width + 4, y + number.Baseline - unit.Baseline));

            bool limiting = reduction < 0.89f && !Muted;
            string sub = Muted ? "silenciado" : (limiting ? "limitador " + Theme.Decibels(reduction) : Theme.Decibels(Level));
            FormattedText info = Theme.Text(this, sub, Theme.DigitFace, 13, limiting ? Theme.AmberBrush : Theme.DimBrush);
            dc.DrawText(info, new Point(cx - info.Width / 2, y + number.Height - 2));
        }

        protected override void BeginDrag(Point p)
        {
            double d = Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy));
            angular = d > radius - 30;
            startY = p.Y;
            startPos = Theme.ToPosition(Level, Max);
            if (angular) Drag(p);
        }

        protected override void Drag(Point p)
        {
            float pos;
            if (angular)
            {
                double a = Math.Atan2(p.Y - cy, p.X - cx) * 180 / Math.PI - StartAngle;
                while (a < 0) a += 360;
                if (a > Sweep) a = a > Sweep + 45 ? 0 : Sweep;
                pos = (float)(a / Sweep);
                // Cruzar el hueco de abajo no debe saltar de 0 a 500 de golpe.
                if (IsMouseCaptured && Math.Abs(pos - Theme.ToPosition(Level, Max)) > 0.6f) return;
            }
            else pos = startPos + (float)((startY - p.Y) / 280);
            Edit(Theme.ToLevel(pos, Max), true);
        }
    }

    /// <summary>Deslizador vertical (canal de la mesa) u horizontal (salidas), con medidor de nivel incorporado.</summary>
    public sealed class LevelSlider : LevelControl
    {
        private double grab;
        public Orientation Orientation { get; set; }

        private bool Vertical { get { return Orientation == Orientation.Vertical; } }
        private double ThumbLong { get { return Vertical ? 20 : 10; } }
        private double Travel { get { return Math.Max(1, (Vertical ? ActualHeight : ActualWidth) - ThumbLong); } }

        private double Along(float pos) { return Vertical ? ThumbLong / 2 + (1 - pos) * Travel : ThumbLong / 2 + pos * Travel; }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 10 || h < 10) return;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
            if (Vertical) RenderVertical(dc, w); else RenderHorizontal(dc, h);
        }

        private void RenderVertical(DrawingContext dc, double w)
        {
            double top = Along(1f), bottom = Along(0f), track = w / 2;

            // Escala
            int[] marks = Max > 1f ? new int[] { 0, 50, 100, 200, 300, 400, 500 } : new int[] { 0, 25, 50, 75, 100 };
            foreach (int m in marks)
            {
                double y = Math.Round(Along(Theme.ToPosition(m / 100f, Max)));
                bool hundred = m == 100;
                FormattedText t = Theme.Text(this, m.ToString(), hundred ? Theme.DigitBold : Theme.DigitFace, 11, hundred ? Theme.TextBrush : Theme.DimBrush);
                dc.DrawText(t, new Point(track - 23 - t.Width, y - t.Height / 2));
                dc.DrawRectangle(hundred ? Theme.DimBrush : Theme.Ink3Brush, null, new Rect(track - 18, y - 0.5, hundred ? 36 : 12, 1));
            }

            // Carril con el color de cada zona
            dc.DrawRoundedRectangle(Theme.Ink2Brush, null, new Rect(track - 3, top, 6, bottom - top), 3, 3);
            double at = Along(Theme.ToPosition(Level, Max));
            if (!Muted)
                for (double y = bottom; y > at; y -= 3)
                {
                    float p = (float)((bottom - y) / (bottom - top));
                    double h = Math.Min(3.4, y - at);
                    dc.DrawRectangle(Theme.LevelBrush(Theme.ToLevel(p, Max)), null, new Rect(track - 3, y - h, 6, h));
                }

            // Medidor
            double mx = track + 25;
            int n = (int)((bottom - top) / 5);
            int lit = Muted ? 0 : (int)Math.Round(ShownPeak * n);
            for (int i = 0; i < n; i++)
            {
                Brush b = Theme.Ink2Brush;
                if (i < lit) b = i < n * 0.75 ? Theme.MintBrush : (i < n * 0.94 ? Theme.AmberBrush : Theme.CoralBrush);
                dc.DrawRectangle(b, null, new Rect(mx, bottom - i * 5 - 3, 6, 3));
            }

            // Mando de fader
            Rect thumb = new Rect(track - 17, at - 10, 34, 20);
            LinearGradientBrush face = new LinearGradientBrush(Color.FromRgb(0x59, 0x61, 0x7D), Color.FromRgb(0x3A, 0x41, 0x58), 90);
            face.Freeze();
            Pen rim = new Pen(ShowFocus ? Theme.TextBrush : Theme.Solid(Theme.Ink0), ShowFocus ? 2 : 1);
            rim.Freeze();
            dc.DrawRoundedRectangle(face, rim, thumb, 5, 5);
            dc.DrawRoundedRectangle(ActiveBrush(Level), null, new Rect(track - 11, at - 1.25, 22, 2.5), 1.2, 1.2);
        }

        private void RenderHorizontal(DrawingContext dc, double h)
        {
            double left = Along(0f), right = Along(1f), y = h / 2;
            dc.DrawRoundedRectangle(Theme.Ink3Brush, null, new Rect(left - 3, y - 3, right - left + 6, 6), 3, 3);
            double at = Along(Theme.ToPosition(Level, Max));
            if (!Muted)
            {
                for (double x = left; x < at; x += 3)
                    dc.DrawRectangle(Theme.LevelBrush(Theme.ToLevel((float)((x - left) / (right - left)), Max)), null, new Rect(x, y - 3, Math.Min(3.4, at - x), 6));
            }
            if (Max > 1f) dc.DrawRectangle(Theme.DimBrush, null, new Rect(Math.Round(Along(Theme.ToPosition(1f, Max))) - 0.5, y - 7, 1, 14));
            Pen rim = new Pen(ShowFocus ? Theme.AmberBrush : Theme.Solid(Theme.Ink0), ShowFocus ? 2 : 1.5);
            rim.Freeze();
            dc.DrawRoundedRectangle(Muted ? Theme.DimBrush : Theme.TextBrush, rim, new Rect(at - 5, y - 9, 10, 18), 4, 4);
        }

        private double Coordinate(Point p) { return Vertical ? p.Y : p.X; }

        protected override void BeginDrag(Point p)
        {
            double at = Along(Theme.ToPosition(Level, Max)), c = Coordinate(p);
            grab = Math.Abs(c - at) <= ThumbLong / 2 + 2 ? c - at : 0;
            if (grab == 0) Drag(p);
        }

        protected override void Drag(Point p)
        {
            double t = (Coordinate(p) - grab - ThumbLong / 2) / Travel;
            Edit(Theme.ToLevel((float)(Vertical ? 1 - t : t), Max), true);
        }
    }
}
