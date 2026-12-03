using Windows.Media.Control;

namespace TrulaAutoPause;

internal sealed class WindowsMedia
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(3);
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private Session[] previous = [];

    public IReadOnlyList<IMediaSession>? Sessions { get; private set; }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            (manager, previous) = await Task.Run(() => ReadSessionsAsync(cancellationToken), cancellationToken)
                .WaitAsync(cancellationToken);
            Sessions = previous;
        }
        catch
        {
            manager = null;
            Sessions = null;
            throw;
        }
    }

    private async Task<(GlobalSystemMediaTransportControlsSessionManager Manager, Session[] Sessions)> ReadSessionsAsync(
        CancellationToken cancellationToken)
    {
        var current = manager;
        if (current is null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(OperationTimeout);
            current = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(deadline.Token);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var sessions = current.GetSessions()
            .Select(session => previous.FirstOrDefault(entry => entry.Native.Equals(session)) ?? new Session(session))
            .ToArray();
        return (current, sessions);
    }

    private sealed class Session(GlobalSystemMediaTransportControlsSession native) : IMediaSession
    {
        public GlobalSystemMediaTransportControlsSession Native { get; } = native;
        public string Id { get; } = native.SourceAppUserModelId;

        public Playback State => Native.GetPlaybackInfo()?.PlaybackStatus switch
        {
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => Playback.Playing,
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => Playback.Paused,
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed or
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped => Playback.Unavailable,
            _ => Playback.Other
        };

        public async Task<bool> TryPauseAsync()
        {
            using var deadline = new CancellationTokenSource(OperationTimeout);
            return await Native.TryPauseAsync().AsTask(deadline.Token);
        }

        public async Task<bool> TryPlayAsync()
        {
            using var deadline = new CancellationTokenSource(OperationTimeout);
            return await Native.TryPlayAsync().AsTask(deadline.Token);
        }
    }
}
