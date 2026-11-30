using Windows.Media.Control;
using Windows.Storage.Streams;

namespace GlassBar.Widgets;

public sealed record MediaSnapshot(
    bool HasSession,
    string Title,
    string Artist,
    bool IsPlaying,
    byte[]? ThumbnailBytes,
    int ThumbnailVersion,
    double PositionSeconds = 0,
    double DurationSeconds = 0,
    DateTimeOffset TimelineUpdatedUtc = default)
{
    public float GetCurrentProgress()
    {
        if (!HasSession || DurationSeconds <= 0.5)
            return 0f;

        double elapsed = PositionSeconds;
        if (IsPlaying && TimelineUpdatedUtc != default)
        {
            double delta = (DateTimeOffset.UtcNow - TimelineUpdatedUtc).TotalSeconds;
            if (delta > 0 && delta < 3600)
                elapsed += delta;
        }

        return (float)Math.Clamp(elapsed / DurationSeconds, 0.0, 1.0);
    }
}

/// <summary>
/// Event-driven Windows 11 Global System Media Transport Controls (GSMTC) integration.
/// Detects Spotify, YouTube/Brave/Chrome, Apple Music, VLC, etc., with live album art,
/// real-time playback timeline progress, and transport controls.
/// </summary>
public sealed class MediaSessionProvider : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private int _thumbVersion;
    private bool _disposed;

    public event Action? MediaChanged;

    public MediaSnapshot Current { get; private set; } = new(false, string.Empty, string.Empty, false, null, 0);

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_disposed || _manager is null) return;

            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            _manager.SessionsChanged += OnSessionsChanged;
            AttachSession(_manager.GetCurrentSession());
            await RefreshPropertiesAsync();
        }
        catch
        {
            // GSMTC unavailable in restricted session
        }
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        if (_disposed) return;
        AttachSession(sender.GetCurrentSession());
        _ = RefreshPropertiesAsync();
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        if (_disposed) return;
        AttachSession(sender.GetCurrentSession());
        _ = RefreshPropertiesAsync();
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (_currentSession is not null)
        {
            _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }

        _currentSession = session;

        if (_currentSession is not null)
        {
            _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
        }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        if (_disposed) return;
        _ = RefreshPropertiesAsync();
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        if (_disposed) return;
        _ = RefreshPropertiesAsync();
    }

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        if (_disposed) return;
        RefreshTimelineOnly();
    }

    private void RefreshTimelineOnly()
    {
        var session = _currentSession;
        if (session is null || !Current.HasSession) return;

        try
        {
            var (pos, dur, updated) = ReadTimeline(session);
            Current = Current with
            {
                PositionSeconds = pos,
                DurationSeconds = dur,
                TimelineUpdatedUtc = updated
            };
            MediaChanged?.Invoke();
        }
        catch { }
    }

    private async Task RefreshPropertiesAsync()
    {
        var session = _currentSession;
        if (session is null)
        {
            Current = new MediaSnapshot(false, string.Empty, string.Empty, false, null, _thumbVersion);
            MediaChanged?.Invoke();
            return;
        }

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var status = playback?.PlaybackStatus;
            bool isActiveStatus = status is GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                                         or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused
                                         or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Changing;
            bool isPlaying = status is GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                                    or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Changing;

            string title = props?.Title?.Trim() ?? string.Empty;
            string artist = props?.Artist?.Trim() ?? string.Empty;

            if (!isActiveStatus || string.IsNullOrEmpty(title))
            {
                Current = new MediaSnapshot(false, string.Empty, string.Empty, false, null, _thumbVersion);
                MediaChanged?.Invoke();
                return;
            }

            byte[]? thumbBytes = Current.ThumbnailBytes;
            bool trackChanged = title != Current.Title || artist != Current.Artist;

            if ((trackChanged || thumbBytes is null) && props?.Thumbnail is not null)
            {
                thumbBytes = await ReadThumbnailBytesAsync(props.Thumbnail);
                _thumbVersion++;
            }
            else if (trackChanged)
            {
                thumbBytes = null;
                _thumbVersion++;
            }

            var (pos, dur, updated) = ReadTimeline(session);

            Current = new MediaSnapshot(true, title, artist, isPlaying, thumbBytes, _thumbVersion, pos, dur, updated);
            MediaChanged?.Invoke();
        }
        catch
        {
            // Session closed or became unavailable
            Current = new MediaSnapshot(false, string.Empty, string.Empty, false, null, _thumbVersion);
            MediaChanged?.Invoke();
        }
    }

    private static (double posSeconds, double durSeconds, DateTimeOffset updatedUtc) ReadTimeline(
        GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var tl = session.GetTimelineProperties();
            if (tl is null) return (0, 0, DateTimeOffset.UtcNow);

            double start = tl.StartTime.TotalSeconds;
            double end = tl.EndTime.TotalSeconds;
            double dur = Math.Max(0, end - start);
            double pos = Math.Max(0, tl.Position.TotalSeconds - start);
            DateTimeOffset updated = tl.LastUpdatedTime.Year > 2000
                ? tl.LastUpdatedTime.ToUniversalTime()
                : DateTimeOffset.UtcNow;
            return (pos, dur, updated);
        }
        catch
        {
            return (0, 0, DateTimeOffset.UtcNow);
        }
    }

    private static async Task<byte[]?> ReadThumbnailBytesAsync(IRandomAccessStreamReference thumbRef)
    {
        try
        {
            using var stream = await thumbRef.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 8 * 1024 * 1024) return null;

            byte[] buffer = new byte[stream.Size];
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(buffer);
            return buffer;
        }
        catch
        {
            return null;
        }
    }

    public void TogglePlayPause()
    {
        var s = _currentSession;
        if (s is not null) _ = s.TryTogglePlayPauseAsync();
    }

    public void NextTrack()
    {
        var s = _currentSession;
        if (s is not null) _ = s.TrySkipNextAsync();
    }

    public void PreviousTrack()
    {
        var s = _currentSession;
        if (s is not null) _ = s.TrySkipPreviousAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AttachSession(null);
        if (_manager is not null)
        {
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            _manager.SessionsChanged -= OnSessionsChanged;
        }
    }
}
