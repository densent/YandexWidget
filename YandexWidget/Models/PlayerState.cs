namespace YandexWidget.Models;

/// <summary>Immutable snapshot of what the widget should display right now.</summary>
public sealed record PlayerState
{
    public bool AppRunning { get; init; }

    public bool HasTrack { get; init; }

    public string Title { get; init; } = string.Empty;

    public string Artist { get; init; } = string.Empty;

    public string Album { get; init; } = string.Empty;

    public byte[]? Artwork { get; init; }

    public bool IsPlaying { get; init; }

    public bool CanPlayPause { get; init; }

    public bool CanNext { get; init; }

    public bool CanPrevious { get; init; }

    public TimeSpan Position { get; init; }

    public TimeSpan Duration { get; init; }

    public static PlayerState Idle(bool appRunning) => new() { AppRunning = appRunning };
}
