using Windows.Media.Control;

namespace TrulaAutoPause;

internal sealed class WindowsMedia(Action<string> log)
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(3);
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private Session[] previous = [];

    public IReadOnlyList<IMediaSession>? Sessions { get; private set; }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (manager is null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(OperationTimeout);
                manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(deadline.Token);
            }

            previous = manager.GetSessions()
                .Select(session => previous.FirstOrDefault(entry => entry.Native.Equals(session)) ?? new Session(session))
                .ToArray();
            Sessions = previous;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            if (Sessions is not null || manager is not null)
                log($"Список медиасессий Windows временно недоступен ({error.GetType().Name}).");
            manager = null;
            Sessions = null;
        }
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
