using Windows.Media.Control;
using Windows.Storage.Streams;

namespace GlassBar.Widgets;

public sealed record MediaSnapshot(
    bool HasSession,
    string Title,
    string Artist,
    bool IsPlaying,
    byte[]? ThumbnailBytes,
    int ThumbnailVersion);

/// <summary>
/// Event-driven Windows 11 Global System Media Transport Controls (GSMTC) integration.
/// Detects Spotify, YouTube/Chrome, Apple Music, VLC, etc., with live album art and playback controls.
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

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (_currentSession is not null)
        {
            _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
        }

        _currentSession = session;

        if (_currentSession is not null)
        {
            _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged += OnPlaybackInfoChanged;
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
            bool isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            string title = props?.Title?.Trim() ?? string.Empty;
            string artist = props?.Artist?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(title))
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

            Current = new MediaSnapshot(true, title, artist, isPlaying, thumbBytes, _thumbVersion);
            MediaChanged?.Invoke();
        }
        catch
        {
            // Session may have just closed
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
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
    }
}
