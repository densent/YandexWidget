using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.Control;
using Windows.Storage.Streams;
using YandexWidget.Models;

namespace YandexWidget.Services;

/// <summary>
/// Reads metadata/timeline/playback state of Yandex Music through the system
/// Global System Media Transport Controls (SMTC) and sends transport commands back.
/// Yandex Music publishes its navigator.mediaSession here as "ru.yandex.desktop.music".
/// </summary>
public sealed class YandexMusicService : IDisposable
{
    public const string YandexAppUserModelId = "ru.yandex.desktop.music";

    private static readonly TimeSpan TrackLossGracePeriod = TimeSpan.FromSeconds(4);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private PlayerState? _lastPublished;
    private PlayerState? _lastTrackState;
    private long _trackMissingSince;
    private string? _artworkKey;
    private byte[]? _artwork;
    private Task? _loop;
    private bool _disposed;

    /// <summary>Raised on a background thread whenever the displayed state changes.</summary>
    public event Action<PlayerState>? StateChanged;

    public void Start()
    {
        if (_loop is not null || _disposed)
            return;

        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public async Task<bool> TogglePlayPauseAsync()
    {
        var session = GetYandexSession();
        if (session is null)
            return false;

        try
        {
            var ok = await session.TryTogglePlayPauseAsync();
            if (!ok)
            {
                var status = session.GetPlaybackInfo().PlaybackStatus;
                ok = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                    ? await session.TryPauseAsync()
                    : await session.TryPlayAsync();
            }

            ScheduleRefresh();
            return ok;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[YandexWidget] TogglePlayPause failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> SkipNextAsync()
    {
        var session = GetYandexSession();
        if (session is null)
            return false;

        try
        {
            var ok = await session.TrySkipNextAsync();
            ScheduleRefresh();
            return ok;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[YandexWidget] SkipNext failed: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> SkipPreviousAsync()
    {
        var session = GetYandexSession();
        if (session is null)
            return false;

        try
        {
            var ok = await session.TrySkipPreviousAsync();
            ScheduleRefresh();
            return ok;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[YandexWidget] SkipPrevious failed: {ex.Message}");
            return false;
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            bool hasSession = false;

            try
            {
                if (_manager is null)
                    _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

                var state = ApplyTrackLossGrace(await BuildStateAsync(token));
                hasSession = state.HasTrack;
                Publish(state);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[YandexWidget] SMTC poll failed: {ex.Message}");
            }

            try
            {
                await Task.Delay(hasSession ? 600 : 1500, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void ScheduleRefresh()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(130);
                var state = ApplyTrackLossGrace(await BuildStateAsync(_cts.Token));
                Publish(state);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[YandexWidget] Refresh after command failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Yandex Music briefly withdraws SMTC metadata while switching tracks.
    /// Hold the last track for a few seconds so the widget does not flash an
    /// idle state between songs. When the app exits (AppRunning == false) the
    /// idle state is shown immediately.
    /// </summary>
    private PlayerState ApplyTrackLossGrace(PlayerState state)
    {
        if (state.HasTrack)
        {
            _lastTrackState = state;
            _trackMissingSince = 0;
            return state;
        }

        if (state.AppRunning && _lastTrackState is { HasTrack: true } previous)
        {
            var now = Stopwatch.GetTimestamp();
            if (_trackMissingSince == 0)
                _trackMissingSince = now;

            if ((now - _trackMissingSince) < TrackLossGracePeriod.TotalSeconds * Stopwatch.Frequency)
                return previous;
        }

        _lastTrackState = null;
        _trackMissingSince = 0;
        return state;
    }

    private async Task<PlayerState> BuildStateAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var manager = _manager;
            if (manager is null)
                return PlayerState.Idle(YandexMusicLauncher.IsRunning());

            GlobalSystemMediaTransportControlsSession? session = null;
            foreach (var candidate in manager.GetSessions())
            {
                if (IsYandexSession(candidate))
                {
                    session = candidate;
                    break;
                }
            }

            if (session is null)
                return PlayerState.Idle(YandexMusicLauncher.IsRunning());

            GlobalSystemMediaTransportControlsSessionMediaProperties media;
            try
            {
                media = await session.TryGetMediaPropertiesAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[YandexWidget] TryGetMediaProperties failed: {ex.Message}");
                return PlayerState.Idle(YandexMusicLauncher.IsRunning());
            }

            var title = (media.Title ?? string.Empty).Trim();
            var artist = (media.Artist ?? string.Empty).Trim();
            var album = (media.AlbumTitle ?? string.Empty).Trim();

            if (title.Length == 0)
                return PlayerState.Idle(true);

            var key = $"{title}\u001F{artist}\u001F{album}";
            if (!string.Equals(key, _artworkKey, StringComparison.Ordinal))
            {
                _artworkKey = key;
                _artwork = await TryLoadArtworkAsync(media.Thumbnail);
            }

            var playback = session.GetPlaybackInfo();
            var controls = playback.Controls;
            var isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var canPlayPause = controls.IsPlayEnabled || controls.IsPauseEnabled;

            var timeline = session.GetTimelineProperties();
            var position = timeline.Position;
            if (isPlaying)
                position += DateTimeOffset.Now - timeline.LastUpdatedTime;
            if (position < TimeSpan.Zero)
                position = TimeSpan.Zero;

            var duration = timeline.EndTime > timeline.StartTime
                ? timeline.EndTime - timeline.StartTime
                : timeline.EndTime;
            if (duration < TimeSpan.Zero)
                duration = TimeSpan.Zero;
            if (duration > TimeSpan.Zero && position > duration)
                position = duration;

            return new PlayerState
            {
                AppRunning = true,
                HasTrack = true,
                Title = title,
                Artist = artist,
                Album = album,
                Artwork = _artwork,
                IsPlaying = isPlaying,
                CanPlayPause = canPlayPause,
                CanNext = controls.IsNextEnabled,
                CanPrevious = controls.IsPreviousEnabled,
                Position = position,
                Duration = duration,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<byte[]?> TryLoadArtworkAsync(IRandomAccessStreamReference? thumbnail)
    {
        if (thumbnail is null)
            return null;

        try
        {
            using var randomAccess = await thumbnail.OpenReadAsync();
            if (randomAccess.Size == 0 || randomAccess.Size > 16 * 1024 * 1024)
                return null;

            var buffer = new byte[randomAccess.Size];
            using var stream = randomAccess.AsStreamForRead();
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total));
                if (read <= 0)
                    break;
                total += read;
            }

            if (total == 0)
                return null;
            if (total < buffer.Length)
                Array.Resize(ref buffer, total);
            return buffer;
        }
        catch (Exception ex)
        {
            // Transient network errors: keep _artworkKey different next time by
            // clearing it, so the next poll retries loading the cover.
            Debug.WriteLine($"[YandexWidget] Artwork load failed: {ex.Message}");
            _artworkKey = null;
            return null;
        }
    }

    private GlobalSystemMediaTransportControlsSession? GetYandexSession()
    {
        var manager = _manager;
        if (manager is null)
            return null;

        try
        {
            foreach (var candidate in manager.GetSessions())
            {
                if (IsYandexSession(candidate))
                    return candidate;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[YandexWidget] Cannot enumerate SMTC sessions: {ex.Message}");
        }

        return null;
    }

    private static bool IsYandexSession(GlobalSystemMediaTransportControlsSession session)
    {
        string? id;
        try
        {
            id = session.SourceAppUserModelId;
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrEmpty(id))
            return false;

        return string.Equals(id, YandexAppUserModelId, StringComparison.OrdinalIgnoreCase)
            || (id.Contains("yandex", StringComparison.OrdinalIgnoreCase)
                && id.Contains("music", StringComparison.OrdinalIgnoreCase));
    }

    private void Publish(PlayerState state)
    {
        if (Equals(_lastPublished, state))
            return;

        _lastPublished = state;
        StateChanged?.Invoke(state);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _cts.Cancel();
        _gate.Dispose();
        _cts.Dispose();
    }
}
