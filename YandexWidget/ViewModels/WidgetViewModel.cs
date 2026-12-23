using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using YandexWidget.Models;
using YandexWidget.Services;

namespace YandexWidget.ViewModels;

public enum WidgetLayoutMode
{
    Expanded,
    Compact,
    Mini,
}

/// <summary>State and commands behind the taskbar widget UI.</summary>
public sealed class WidgetViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly Color DarkSurface = Color.FromArgb("#1C1C1C");
    private static readonly Color DarkBorder = Color.FromArgb("#404040");
    private static readonly Color DarkText = Color.FromArgb("#F5F5F5");
    private static readonly Color DarkSecondaryText = Color.FromArgb("#A8A8A8");
    private static readonly Color DarkAccent = Color.FromArgb("#F2B263");
    private static readonly Color LightText = Color.FromArgb("#1A1A1A");
    private static readonly Color LightSecondaryText = Color.FromArgb("#606060");
    private static readonly Color LightAccent = Color.FromArgb("#C07A16");

    private readonly YandexMusicService _music;
    private readonly ImageSource _placeholderCover = ImageSource.FromFile("cover_placeholder.png");
    private readonly Dictionary<string, ImageSource> _iconCache = new(StringComparer.Ordinal);

    private PlayerState _state = PlayerState.Idle(false);
    private byte[]? _lastArtwork;
    private WidgetLayoutMode _mode = WidgetLayoutMode.Expanded;
    private bool _canExpand = true;
    private bool _disposed;

    private bool _isLightTheme;
    private Color _surfaceColor = DarkSurface;
    private Color _borderColor = DarkBorder;

    private string _title = "Яндекс Музыка";
    private string _artist = "Приложение не запущено";
    private string _tooltip = "Яндекс Музыка";
    private string _playPauseTooltip = "Открыть Яндекс Музыку";
    private bool _hasTrack;
    private bool _isPlaying;
    private bool _canNext;
    private bool _canPrevious;

    private ImageSource _coverSource;
    private ImageSource _previousIcon;
    private ImageSource _nextIcon;
    private ImageSource _playPauseIcon;
    private ImageSource _chevronIcon;

    public WidgetViewModel(YandexMusicService music)
    {
        _music = music;
        _coverSource = _placeholderCover;
        _previousIcon = Icon("icon_prev.png");
        _nextIcon = Icon("icon_next.png");
        _playPauseIcon = Icon("icon_play.png");
        _chevronIcon = Icon("icon_chevron_up.png");

        OpenPlayerCommand = new Command(() => YandexMusicLauncher.OpenOrActivate());
        PlayPauseCommand = new Command(async () => await OnPlayPauseAsync());
        NextCommand = new Command(async () => await OnNextAsync());
        PreviousCommand = new Command(async () => await OnPreviousAsync());
        ToggleCompactCommand = new Command(() => LayoutToggleRequested?.Invoke());

        _music.StateChanged += OnMusicStateChanged;
        ApplyTheme(false, DarkSurface, DarkBorder);
        ApplyState(_state);
        _music.Start();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the user asks to expand/collapse the widget (chevron or tray menu).</summary>
    public event Action? LayoutToggleRequested;

    public ICommand OpenPlayerCommand { get; }

    public ICommand PlayPauseCommand { get; }

    public ICommand NextCommand { get; }

    public ICommand PreviousCommand { get; }

    public ICommand ToggleCompactCommand { get; }

    public string Title
    {
        get => _title;
        private set => SetField(ref _title, value);
    }

    public string Artist
    {
        get => _artist;
        private set => SetField(ref _artist, value);
    }

    public string Tooltip
    {
        get => _tooltip;
        private set => SetField(ref _tooltip, value);
    }

    public string PlayPauseTooltip
    {
        get => _playPauseTooltip;
        private set => SetField(ref _playPauseTooltip, value);
    }

    public bool HasTrack
    {
        get => _hasTrack;
        private set => SetField(ref _hasTrack, value);
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set => SetField(ref _isPlaying, value);
    }

    public bool CanNext
    {
        get => _canNext;
        private set => SetField(ref _canNext, value);
    }

    public bool CanPrevious
    {
        get => _canPrevious;
        private set => SetField(ref _canPrevious, value);
    }

    public ImageSource CoverSource
    {
        get => _coverSource;
        private set => SetField(ref _coverSource, value);
    }

    public ImageSource PreviousIcon
    {
        get => _previousIcon;
        private set => SetField(ref _previousIcon, value);
    }

    public ImageSource NextIcon
    {
        get => _nextIcon;
        private set => SetField(ref _nextIcon, value);
    }

    public ImageSource PlayPauseIcon
    {
        get => _playPauseIcon;
        private set => SetField(ref _playPauseIcon, value);
    }

    public ImageSource ChevronIcon
    {
        get => _chevronIcon;
        private set => SetField(ref _chevronIcon, value);
    }

    public Color SurfaceColor
    {
        get => _surfaceColor;
        private set => SetField(ref _surfaceColor, value);
    }

    public Color BorderColor
    {
        get => _borderColor;
        private set => SetField(ref _borderColor, value);
    }

    public bool IsLightTheme => _isLightTheme;

    public Color TextColor => _isLightTheme ? LightText : DarkText;

    public Color SecondaryTextColor => _isLightTheme ? LightSecondaryText : DarkSecondaryText;

    public Color AccentColor => _isLightTheme ? LightAccent : DarkAccent;

    public WidgetLayoutMode Mode => _mode;

    public bool CanExpand => _canExpand;

    public bool ShowText => _mode != WidgetLayoutMode.Mini;

    public bool ShowExtraTransport => _mode == WidgetLayoutMode.Expanded;

    public bool ShowWaveform => _mode == WidgetLayoutMode.Expanded;

    public bool ShowChevron => _mode != WidgetLayoutMode.Mini && _canExpand;

    public string ChevronTooltip => _mode == WidgetLayoutMode.Expanded ? "Свернуть виджет" : "Развернуть виджет";

    /// <summary>Called by the taskbar host when available space or user preference changes.</summary>
    public void SetLayoutMode(WidgetLayoutMode mode, bool canExpand)
    {
        if (_mode == mode && _canExpand == canExpand)
            return;

        _mode = mode;
        _canExpand = canExpand;

        OnPropertyChanged(nameof(Mode));
        OnPropertyChanged(nameof(CanExpand));
        OnPropertyChanged(nameof(ShowText));
        OnPropertyChanged(nameof(ShowExtraTransport));
        OnPropertyChanged(nameof(ShowWaveform));
        OnPropertyChanged(nameof(ShowChevron));
        OnPropertyChanged(nameof(ChevronTooltip));
        RefreshIcons();
    }

    /// <summary>Called by the taskbar host with the sampled taskbar colours.</summary>
    public void ApplyTheme(bool isLight, Color surface, Color border)
    {
        _isLightTheme = isLight;
        _surfaceColor = surface;
        _borderColor = border;

        OnPropertyChanged(nameof(SurfaceColor));
        OnPropertyChanged(nameof(BorderColor));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(TextColor));
        OnPropertyChanged(nameof(SecondaryTextColor));
        OnPropertyChanged(nameof(AccentColor));

        if (Application.Current is { } app)
        {
            app.Resources["WidgetHoverColor"] = isLight
                ? Color.FromArgb("#14000000")
                : Color.FromArgb("#18FFFFFF");
            app.Resources["WidgetPressedColor"] = isLight
                ? Color.FromArgb("#26000000")
                : Color.FromArgb("#2CFFFFFF");
        }

        RefreshIcons();
    }

    private void OnMusicStateChanged(PlayerState state)
    {
        if (_disposed)
            return;

        if (MainThread.IsMainThread)
            ApplyState(state);
        else
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (!_disposed)
                    ApplyState(state);
            });
    }

    private void ApplyState(PlayerState state)
    {
        if (_disposed)
            return;

        _state = state;

        var idle = !state.HasTrack;
        Title = idle ? "Яндекс Музыка" : state.Title;
        Artist = idle
            ? (state.AppRunning ? "Нет активного трека" : "Приложение не запущено")
            : state.Artist;

        HasTrack = !idle;
        IsPlaying = !idle && state.IsPlaying;
        CanPrevious = !idle && state.CanPrevious;
        CanNext = !idle && state.CanNext;

        if (!ReferenceEquals(state.Artwork, _lastArtwork))
        {
            _lastArtwork = state.Artwork;
            if (state.Artwork is { Length: > 0 } artwork)
            {
                var bytes = artwork;
                CoverSource = ImageSource.FromStream(() => new MemoryStream(bytes, writable: false));
            }
            else
            {
                CoverSource = _placeholderCover;
            }
        }

        Tooltip = BuildTooltip(state);
        PlayPauseTooltip = idle
            ? "Открыть Яндекс Музыку"
            : (state.IsPlaying ? "Пауза" : "Воспроизвести");

        RefreshIcons();
    }

    private void RefreshIcons()
    {
        var suffix = _isLightTheme ? "_dark.png" : ".png";
        PreviousIcon = Icon("icon_prev" + suffix);
        NextIcon = Icon("icon_next" + suffix);
        PlayPauseIcon = Icon((_state.HasTrack && _state.IsPlaying ? "icon_pause" : "icon_play") + suffix);
        ChevronIcon = Icon((_mode == WidgetLayoutMode.Expanded ? "icon_chevron_up" : "icon_chevron_down") + suffix);
    }

    private ImageSource Icon(string fileName)
    {
        if (!_iconCache.TryGetValue(fileName, out var icon))
        {
            icon = ImageSource.FromFile(fileName);
            _iconCache[fileName] = icon;
        }

        return icon;
    }

    private async Task OnPlayPauseAsync()
    {
        if (!_state.HasTrack)
        {
            YandexMusicLauncher.OpenOrActivate();
            return;
        }

        try
        {
            await _music.TogglePlayPauseAsync();
        }
        catch (Exception ex)
        {
            WidgetLog.Error("Play/pause command failed", ex);
        }
    }

    private async Task OnNextAsync()
    {
        if (!_state.HasTrack)
            return;

        try
        {
            await _music.SkipNextAsync();
        }
        catch (Exception ex)
        {
            WidgetLog.Error("Next command failed", ex);
        }
    }

    private async Task OnPreviousAsync()
    {
        if (!_state.HasTrack)
            return;

        try
        {
            await _music.SkipPreviousAsync();
        }
        catch (Exception ex)
        {
            WidgetLog.Error("Previous command failed", ex);
        }
    }

    private static string BuildTooltip(PlayerState state)
    {
        if (!state.HasTrack)
            return "Яндекс Музыка — нажмите, чтобы открыть плеер";

        var line = string.IsNullOrWhiteSpace(state.Artist)
            ? state.Title
            : $"{state.Title} — {state.Artist}";

        if (state.Duration > TimeSpan.Zero)
            line += $"\n{FormatTime(state.Position)} / {FormatTime(state.Duration)}";

        return line;
    }

    private static string FormatTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
            value = TimeSpan.Zero;

        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{(int)value.TotalMinutes}:{value.Seconds:00}";
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _music.StateChanged -= OnMusicStateChanged;
        _music.Dispose();
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
