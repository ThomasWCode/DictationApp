using System.Windows;
using System.Windows.Media;

namespace DictationApp.Overlay;

/// <summary>
/// The Android app's level bars on a pill: five rounded white bars that follow the speaking level, red while recording
/// (amber with the connection down), and accent blue, breathing, while the text is finished and inserted. Drawn by hand
/// and animated per rendered frame only while it is visible and active, so an idle bar costs nothing. The same weights,
/// wobble and smoothing as <c>BubbleView.drawBars</c>; <see cref="Level"/> is already scaled to the user's speaking volume
/// (<see cref="Core.Audio.LevelMeter"/>).
/// </summary>
public sealed class LevelBars : FrameworkElement
{
    public static readonly DependencyProperty LevelProperty =
        DependencyProperty.Register(nameof(Level), typeof(float), typeof(LevelBars), new PropertyMetadata(0f));

    public static readonly DependencyProperty BusyProperty =
        DependencyProperty.Register(nameof(Busy), typeof(bool), typeof(LevelBars), new PropertyMetadata(false, OnLookChanged));

    public static readonly DependencyProperty OfflineProperty =
        DependencyProperty.Register(nameof(Offline), typeof(bool), typeof(LevelBars), new PropertyMetadata(false, OnLookChanged));

    public static readonly DependencyProperty ActiveProperty =
        DependencyProperty.Register(nameof(Active), typeof(bool), typeof(LevelBars), new PropertyMetadata(false, OnLookChanged));

    private const int BarCount = 5;
    private const double MinBar = 0.14;
    private const double BreathMs = 1300;
    private static readonly double[] Weights = [0.55, 0.82, 1.0, 0.82, 0.55];
    private static readonly Color Red = Color.FromRgb(0xE5, 0x48, 0x4D);
    private static readonly Color Amber = Color.FromRgb(0xF5, 0xA5, 0x24);
    private static readonly Color Blue = Color.FromRgb(0x1F, 0x6F, 0xEB);
    private static readonly Brush White = Frozen(new SolidColorBrush(Colors.White));

    private readonly double[] _bars = [MinBar, MinBar, MinBar, MinBar, MinBar];
    private readonly SolidColorBrush _fill = new(Red);
    private bool _animating;
    private TimeSpan _lastFrame;

    public LevelBars()
    {
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    /// <summary>Height of the bars (0..1) for the latest audio frame.</summary>
    public float Level
    {
        get => (float)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    /// <summary>The recording is over and the text is being finished: blue and breathing, bars at rest.</summary>
    public bool Busy
    {
        get => (bool)GetValue(BusyProperty);
        set => SetValue(BusyProperty, value);
    }

    /// <summary>Recording with the connection down: amber instead of red (the recording goes on).</summary>
    public bool Offline
    {
        get => (bool)GetValue(OfflineProperty);
        set => SetValue(OfflineProperty, value);
    }

    /// <summary>A dictation is running (recording or busy): the bars animate.</summary>
    public bool Active
    {
        get => (bool)GetValue(ActiveProperty);
        set => SetValue(ActiveProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (Busy)
        {
            var phase = now % (long)BreathMs / BreathMs;
            var breath = 0.55 + 0.45 * (0.5 + 0.5 * Math.Sin(2 * Math.PI * phase));
            _fill.Color = Color.FromArgb((byte)(255 * breath), Blue.R, Blue.G, Blue.B);
        }
        else
        {
            _fill.Color = Offline ? Amber : Red;
        }

        dc.DrawRoundedRectangle(_fill, null, new Rect(0, 0, w, h), h / 2, h / 2);

        // As on the phone's pill: the bars take 62% of the width and 60% of the height.
        var width = w * 0.62;
        var maxHeight = h * 0.6;
        var step = width / BarCount;
        var barWidth = step * 0.55;
        var shown = Busy ? 0.0 : Math.Clamp(Level, 0f, 1f);
        var t = now / 1000.0;
        var cy = h / 2;
        for (var i = 0; i < BarCount; i++)
        {
            var wobble = 0.78 + 0.22 * Math.Sin(t * 9 + i * 1.7);
            var target = Math.Max(MinBar, shown * Weights[i] * wobble);
            if (_animating)
            {
                _bars[i] += (target - _bars[i]) * 0.35;
            }

            var bh = Math.Max(barWidth, _bars[i] * maxHeight);
            var x = (w - width) / 2 + step * i + (step - barWidth) / 2;
            dc.DrawRoundedRectangle(White, null, new Rect(x, cy - bh / 2, barWidth, bh), barWidth / 2, barWidth / 2);
        }
    }

    private static void OnLookChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var bars = (LevelBars)d;
        bars.UpdateAnimation();
        bars.InvalidateVisual();
    }

    /// <summary>Redraws every rendered frame while shown and active (the phone redraws every animation frame too).</summary>
    private void UpdateAnimation()
    {
        var animate = IsVisible && Active;
        if (animate == _animating)
        {
            return;
        }

        _animating = animate;
        if (animate)
        {
            CompositionTarget.Rendering += OnRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnRendering;
            Array.Fill(_bars, MinBar);
            InvalidateVisual();
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        // Rendering can fire more than once per frame; the smoothing assumes one step per frame.
        if (e is RenderingEventArgs args)
        {
            if (args.RenderingTime == _lastFrame)
            {
                return;
            }

            _lastFrame = args.RenderingTime;
        }

        InvalidateVisual();
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
