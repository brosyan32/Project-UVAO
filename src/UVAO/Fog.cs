using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace UVAO;

internal sealed class Fog : Button
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Stopwatch time = Stopwatch.StartNew();
    private readonly Mist mist = new();
    private bool animated;

    public Fog(Action? click)
    {
        Template = new ControlTemplate(typeof(Button))
        {
            VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
        };
        Content = mist;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Focusable = IsTabStop = click is not null;
        AutomationProperties.SetName(this, click is null ? "Туман" : "Открыть или скрыть UVAO");
        if (click is not null)
        {
            ToolTip = "UVAO · открыть панель";
            Cursor = Cursors.Hand;
            Click += (_, _) => click();
        }
        timer.Tick += (_, _) =>
        {
            mist.Phase = time.Elapsed.TotalSeconds;
            mist.InvalidateVisual();
        };
        IsVisibleChanged += (_, _) => UpdateTimer();
    }

    public void Configure(Color glow, Color surface, bool cat, bool motion)
    {
        mist.Glow = glow;
        mist.Surface = surface;
        mist.Cat = cat;
        animated = motion;
        if (!motion) mist.Phase = 0;
        mist.InvalidateVisual();
        UpdateTimer();
    }

    private void UpdateTimer() => timer.IsEnabled = IsVisible && animated;
    public void Stop() => timer.Stop();

    private sealed class Mist : FrameworkElement
    {
        private static readonly Geometry Ears = Geometry.Parse("M 21,32 L 18,18 L 31,26 Q 39,23 47,26 L 58,18 L 56,32");
        private static readonly (double X, double Y, double R)[] Clouds =
        [
            (18, 30, 18), (34, 41, 22), (54, 35, 18), (32, 24, 21),
            (42, 51, 17), (55, 22, 14), (22, 52, 16)
        ];
        public Color Glow { get; set; }
        public Color Surface { get; set; }
        public bool Cat { get; set; }
        public double Phase { get; set; }

        protected override void OnRender(DrawingContext dc)
        {
            if (ActualWidth <= 0 || ActualHeight <= 0) return;
            dc.PushTransform(new ScaleTransform(ActualWidth / 72, ActualHeight / 72));
            var bounds = new Rect(1, 1, 70, 70);
            dc.PushClip(new RectangleGeometry(bounds, 14, 14));
            var edge = new Pen(new SolidColorBrush(Glow), 1.15);
            dc.DrawRoundedRectangle(new SolidColorBrush(Surface), edge, bounds, 14, 14);
            for (int i = 0; i < Clouds.Length; i++)
            {
                var (x, y, radius) = Clouds[i];
                double phase = Phase * (0.57 + i * 0.045) + i * 1.19;
                byte alpha = (byte)(18 + 116 * Math.Pow((1 + Math.Sin(phase)) / 2, 1.65));
                var color = Color.FromArgb(alpha, Glow.R, Glow.G, Glow.B);
                var brush = new RadialGradientBrush(color, Color.FromArgb(0, Glow.R, Glow.G, Glow.B));
                dc.DrawEllipse(brush, null, new Point(x + 6 * Math.Cos(phase), y + 5 * Math.Sin(phase * 0.8)),
                    radius, radius * 0.76);
            }
            if (Cat) dc.DrawGeometry(null, edge, Ears);
            var spark = new SolidColorBrush(Color.FromArgb(230, Glow.R, Glow.G, Glow.B));
            dc.DrawEllipse(spark, null, new Point(32, 37), 1.6, 1.6);
            dc.DrawEllipse(spark, null, new Point(44, 37), 1.6, 1.6);
            dc.Pop();
            dc.DrawRoundedRectangle(null, edge, bounds, 14, 14);
            dc.Pop();
        }
    }
}
