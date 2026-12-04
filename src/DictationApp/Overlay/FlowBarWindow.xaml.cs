using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DictationApp.Core.Session;
using DictationApp.Core.Settings;
using DictationApp.Windows.Native;
using Microsoft.Extensions.Logging;

namespace DictationApp.Overlay;

/// <summary>
/// Bottom-centre overlay that never takes keyboard focus (WS_EX_NOACTIVATE). Three modes: the full bar
/// (state, live text, chips), a minimal pill showing only the microphone level, or hidden. The full bar
/// lingers briefly after a dictation so the user can read "Nothing heard" or "cleanup skipped".
/// <para>
/// It must be on screen the moment the chord goes down. The window is made at start-up (off screen and transparent), so
/// the first press does not pay for its HWND, layered surface, visual tree and first render; status changes jump the
/// dispatcher queue; and the level updates that arrive ten times a second only move the bars, without placing or showing
/// the window again.
/// </para>
/// </summary>
public partial class FlowBarWindow : Window
{
    private static readonly TimeSpan LingerAfterIdle = TimeSpan.FromMilliseconds(1800);

    private readonly FlowBarViewModel _viewModel;
    private readonly DictationStatusHub _hub;
    private readonly ISettingsStore _settings;
    private readonly ILogger<FlowBarWindow> _logger;
    private readonly DispatcherTimer _hideTimer;
    private nint _targetWindow;
    private bool _attached;
    private FlowBarMode _appliedMode = FlowBarMode.Full;
    private DictationState _lastState = DictationState.Idle;
    private DateTimeOffset? _pressAt;

    public FlowBarWindow(FlowBarViewModel viewModel, DictationStatusHub hub, ISettingsStore settings, ILogger<FlowBarWindow> logger)
    {
        _viewModel = viewModel;
        _hub = hub;
        _settings = settings;
        _logger = logger;
        DataContext = viewModel;
        InitializeComponent();
        _hideTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = LingerAfterIdle };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Hide();
        };
    }

    public void Attach()
    {
        if (_attached)
        {
            return;
        }

        _attached = true;
        _hub.Changed += status => Dispatcher.BeginInvoke(DispatcherPriority.Send, () => OnStatus(status));
        _hub.Flashed += () => Dispatcher.BeginInvoke(Flash);
        Prewarm();
    }

    /// <summary>
    /// Shows the window once, off screen and fully transparent, and hides it when the dispatcher is idle: the first press
    /// then finds the window made and rendered once. It never takes focus (no-activate tool window).
    /// </summary>
    private void Prewarm()
    {
        if (_settings.Current.FlowBarMode == FlowBarMode.Hidden)
        {
            return;
        }

        ApplyMode(_settings.Current.FlowBarMode);
        Opacity = 0;
        Left = -10_000;
        Top = -10_000;
        Show();
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            // A press may have come meanwhile: then the bar is placed and stays shown.
            if (!_hub.Current.IsActive)
            {
                Hide();
            }

            Opacity = 1;
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        WindowHelper.MakeNoActivateToolWindow(hwnd);
    }

    private void OnStatus(DictationStatus status)
    {
        _viewModel.Apply(status);
        var mode = _settings.Current.FlowBarMode;
        var sameState = status.State == _lastState;
        _lastState = status.State;
        if (mode == FlowBarMode.Hidden)
        {
            if (IsVisible)
            {
                Hide();
            }

            return;
        }

        // A level or live-text update: the bars and text follow their bindings; the window is already placed and shown.
        if (status.IsActive && sameState && mode == _appliedMode && IsVisible && Opacity > 0)
        {
            return;
        }

        ApplyMode(mode);
        if (status.IsActive)
        {
            _hideTimer.Stop();
            Opacity = 1;
            if (status.State == DictationState.Arming)
            {
                _targetWindow = WindowHelper.GetForegroundWindow();
            }

            Reposition();
            if (!IsVisible)
            {
                Show();
                LogWhenOnScreen(status.StartedAt);
            }

            AnimateDot(status.State == DictationState.Recording);
        }
        else
        {
            AnimateDot(false);
            if (IsVisible)
            {
                // The minimal pill has nothing to say once idle; the full bar lingers to show its badge.
                if (mode == FlowBarMode.Minimal || string.IsNullOrEmpty(status.Badge))
                {
                    Hide();
                }
                else
                {
                    _hideTimer.Stop();
                    _hideTimer.Start();
                }
            }
        }
    }

    private void ApplyMode(FlowBarMode mode)
    {
        if (mode == _appliedMode && IsLoaded)
        {
            return;
        }

        _appliedMode = mode;
        var minimal = mode == FlowBarMode.Minimal;
        Root.Visibility = minimal ? Visibility.Collapsed : Visibility.Visible;
        MiniRoot.Visibility = minimal ? Visibility.Visible : Visibility.Collapsed;
        InvalidateMeasure();
    }

    private void Reposition()
    {
        var anchor = _targetWindow != 0 && WindowHelper.IsWindow(_targetWindow) ? _targetWindow : WindowHelper.GetForegroundWindow();
        var (left, _, right, bottom) = WindowHelper.GetWorkArea(anchor);
        var scale = WindowHelper.GetDpiScale(anchor);
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = DesiredSize.Width > 0 ? DesiredSize.Width : ActualWidth;
        var height = DesiredSize.Height > 0 ? DesiredSize.Height : ActualHeight;
        var centreX = (left + right) / 2.0 / scale;
        Left = centreX - width / 2;
        Top = bottom / scale - height - (_appliedMode == FlowBarMode.Minimal ? 6 : 12);
    }

    private void AnimateDot(bool pulse)
    {
        if (pulse)
        {
            var anim = new DoubleAnimation(1.0, 0.35, TimeSpan.FromMilliseconds(650)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            Dot.BeginAnimation(OpacityProperty, anim);
            Dot.Fill = (Brush)FindResource("RecordingBrush");
        }
        else
        {
            Dot.BeginAnimation(OpacityProperty, null);
            Dot.Opacity = 1.0;
            Dot.Fill = (Brush)FindResource("AccentBrush");
        }
    }

    /// <summary>Logs, once the bar has been drawn, how long after the press it appeared (for the debug log only).</summary>
    private void LogWhenOnScreen(DateTimeOffset? pressedAt)
    {
        if (pressedAt is null || pressedAt == _pressAt)
        {
            return;
        }

        _pressAt = pressedAt;
        EventHandler? rendered = null;
        rendered = (_, _) =>
        {
            CompositionTarget.Rendering -= rendered;
            _logger.LogDebug("Flow bar on screen {Ms} ms after the press", (int)(DateTimeOffset.UtcNow - pressedAt.Value).TotalMilliseconds);
        };
        CompositionTarget.Rendering += rendered;
    }

    private void Flash()
    {
        if (!IsVisible)
        {
            return;
        }

        var target = _appliedMode == FlowBarMode.Minimal ? MiniRoot : Root;
        var brush = new SolidColorBrush(Colors.White);
        target.BorderBrush = brush;
        var anim = new ColorAnimation(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF), TimeSpan.FromMilliseconds(400));
        brush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
    }
}
