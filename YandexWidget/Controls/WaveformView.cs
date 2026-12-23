using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace YandexWidget.Controls;

/// <summary>
/// Animated amber audio waveform drawn by MAUI Graphics.
/// While playing it pulses like an equalizer; when paused it settles to a dimmer
/// static shape; without a track it turns into grey dots.
/// </summary>
public sealed class WaveformView : GraphicsView
{
    public static readonly BindableProperty IsPlayingProperty = BindableProperty.Create(
        nameof(IsPlaying), typeof(bool), typeof(WaveformView), false, propertyChanged: OnVisualStateChanged);

    public static readonly BindableProperty HasTrackProperty = BindableProperty.Create(
        nameof(HasTrack), typeof(bool), typeof(WaveformView), false, propertyChanged: OnVisualStateChanged);

    public static readonly BindableProperty IsLightThemeProperty = BindableProperty.Create(
        nameof(IsLightTheme), typeof(bool), typeof(WaveformView), false, propertyChanged: OnVisualStateChanged);

    private readonly WaveformDrawable _drawable = new();
    private IDispatcherTimer? _timer;
    private long _lastTick;
    private double _level;
    private double _time;
    private bool _isLoaded;

    public WaveformView()
    {
        Drawable = _drawable;
        BackgroundColor = Colors.Transparent;
        InputTransparent = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public bool HasTrack
    {
        get => (bool)GetValue(HasTrackProperty);
        set => SetValue(HasTrackProperty, value);
    }

    public bool IsLightTheme
    {
        get => (bool)GetValue(IsLightThemeProperty);
        set => SetValue(IsLightThemeProperty, value);
    }

    private double TargetLevel => !HasTrack ? 0.0 : IsPlaying ? 1.0 : 0.52;

    private static void OnVisualStateChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is WaveformView view)
            view.EnsureTimer();
    }

    private void OnLoaded(object? sender, EventArgs e)
    {
        _isLoaded = true;
        _lastTick = Stopwatch.GetTimestamp();
        EnsureTimer();
    }

    private void OnUnloaded(object? sender, EventArgs e)
    {
        _isLoaded = false;
        StopTimer();
    }

    protected override void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);

        if (propertyName != nameof(IsVisible))
            return;

        if (IsVisible)
        {
            _lastTick = Stopwatch.GetTimestamp();
            EnsureTimer();
        }
        else
        {
            StopTimer();
        }
    }

    private void EnsureTimer()
    {
        // Collapsed layouts keep the control loaded, so visibility decides
        // whether the 30 fps timer is allowed to run.
        if (!_isLoaded || !IsVisible)
        {
            StopTimer();
            return;
        }

        _lastTick = Stopwatch.GetTimestamp();

        if (IsPlaying || Math.Abs(_level - TargetLevel) > 0.003)
            StartTimer();
        else
        {
            StopTimer();
            PushToDrawable();
            Invalidate();
        }
    }

    private void StartTimer()
    {
        if (_timer is null)
        {
            _timer = Dispatcher.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(33);
            _timer.IsRepeating = true;
            _timer.Tick += OnTick;
        }

        if (!_timer.IsRunning)
            _timer.Start();
    }

    private void StopTimer()
    {
        if (_timer is { IsRunning: true })
            _timer.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp((now - _lastTick) / (double)Stopwatch.Frequency, 0.0, 0.1);
        _lastTick = now;

        var target = TargetLevel;
        var speed = IsPlaying ? 7.5 : 5.0;
        _level += (target - _level) * (1.0 - Math.Exp(-speed * dt));

        if (IsPlaying)
            _time += dt;

        if (!IsPlaying && Math.Abs(_level - target) < 0.003)
        {
            _level = target;
            PushToDrawable();
            Invalidate();
            StopTimer();
            return;
        }

        PushToDrawable();
        Invalidate();
    }

    private void PushToDrawable()
    {
        _drawable.Level = _level;
        _drawable.Time = _time;
        _drawable.HasTrack = HasTrack;
        _drawable.IsLightTheme = IsLightTheme;
    }
}

internal sealed class WaveformDrawable : IDrawable
{
    private const int BarCount = 24;

    public double Level { get; set; }

    public double Time { get; set; }

    public bool HasTrack { get; set; }

    public bool IsLightTheme { get; set; }

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        canvas.SaveState();
        canvas.Antialias = true;

        var width = dirtyRect.Width;
        var height = dirtyRect.Height;
        var step = width / BarCount;
        var barWidth = MathF.Min(2.7f, step * 0.58f);
        var radius = barWidth / 2f;
        const float minHeight = 2.4f;
        var maxHeight = MathF.Max(minHeight, height - 4f);

        var level = (float)Math.Clamp(Level, 0.0, 1.0);
        var idleColor = IsLightTheme ? Color.FromArgb("#8F8F8F") : Color.FromArgb("#585858");
        var dimColor = IsLightTheme ? Color.FromArgb("#D3A76B") : Color.FromArgb("#8C6C47");
        var hotColor = IsLightTheme ? Color.FromArgb("#C07A16") : Color.FromArgb("#F2B263");
        var glow = Math.Clamp((level - 0.2f) / 0.8f, 0.0f, 1.0f);
        canvas.FillColor = !HasTrack ? idleColor : Lerp(dimColor, hotColor, glow);

        for (var i = 0; i < BarCount; i++)
        {
            var shape = Shape(i, HasTrack && IsAnimating ? Time : 0.0);
            var barHeight = minHeight + (maxHeight - minHeight) * level * shape;
            var x = i * step + (step - barWidth) / 2f;
            var y = (height - barHeight) / 2f;
            canvas.FillRoundedRectangle(x, y, barWidth, barHeight, radius);
        }

        canvas.RestoreState();
    }

    private bool IsAnimating => Level > 0.6;

    private static float Shape(int index, double time)
    {
        var x = (index + 0.5) / BarCount;
        var envelope = 0.58 + 0.42 * Math.Sin(Math.PI * x);
        var a = 0.26 * Math.Sin(time * 5.1 + index * 0.83);
        var b = 0.18 * Math.Sin(time * 3.3 - index * 1.41 + 1.2);
        var c = 0.11 * Math.Sin(time * 8.6 + index * 0.37 + 0.4);
        var d = 0.09 * Math.Cos(index * 2.15 - time * 2.7);
        var value = (0.62 + a + b + c + d) * envelope;
        return (float)Math.Clamp(value, 0.14, 1.0);
    }

    private static Color Lerp(Color from, Color to, float amount)
    {
        return new Color(
            from.Red + (to.Red - from.Red) * amount,
            from.Green + (to.Green - from.Green) * amount,
            from.Blue + (to.Blue - from.Blue) * amount,
            from.Alpha + (to.Alpha - from.Alpha) * amount);
    }
}
