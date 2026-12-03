namespace TrulaAutoPause;

internal enum AudioState { Waiting, Loud, Quiet }

internal sealed class AudioGate
{
    private static readonly TimeSpan MeterFreshness = TimeSpan.FromMilliseconds(750);
    private TimeSpan? lastSample;
    private TimeSpan since;
    private bool loud;

    public void Observe(double? level, int thresholdDb, TimeSpan now)
    {
        bool above = level > thresholdDb;
        if (lastSample is null || now - lastSample.Value > MeterFreshness || loud != above)
            since = now;
        lastSample = now;
        loud = above;
    }

    public void Disconnect(TimeSpan now)
    {
        // A stopped meter cannot keep the player's pause indefinitely.
        if (loud)
            since = now;
        lastSample = null;
        loud = false;
    }

    public void Reset(TimeSpan now)
    {
        lastSample = null;
        since = now;
        loud = false;
    }

    public AudioState State(TimeSpan now, AppSettings settings)
    {
        if (!loud)
            return now - since >= TimeSpan.FromSeconds(settings.ResumeDelaySec) ? AudioState.Quiet : AudioState.Waiting;

        TimeSpan staleAt = lastSample!.Value + MeterFreshness;
        if (now >= staleAt)
            return now - staleAt >= TimeSpan.FromSeconds(settings.ResumeDelaySec) ? AudioState.Quiet : AudioState.Waiting;

        return lastSample.Value - since >= TimeSpan.FromMilliseconds(settings.TriggerDelayMs) ? AudioState.Loud : AudioState.Waiting;
    }
}

internal enum Playback { Unavailable, Playing, Paused, Other }

internal interface IMediaSession
{
    string Id { get; }
    Playback State { get; }
    Task<bool> TryPauseAsync();
    Task<bool> TryPlayAsync();
}

internal sealed class MusicAutomation(Action<string> log)
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PauseSettleTime = TimeSpan.FromMilliseconds(750);

    private IMediaSession? pausedSession;
    private string? pausedSelection;
    private TimeSpan pauseSent;
    private TimeSpan nextPauseAttempt;
    private TimeSpan nextPlayAttempt;
    private bool manuallyResumed;

    public async Task TickAsync(AppSettings settings, AudioState audio, IReadOnlyList<IMediaSession>? sessions,
        TimeSpan now, bool exiting = false)
    {
        if (audio == AudioState.Quiet || !settings.AutomationEnabled)
        {
            manuallyResumed = false;
            nextPauseAttempt = now;
        }

        if (pausedSession is { } owner)
        {
            if (sessions is not null && !sessions.Contains(owner))
            {
                ForgetPause();
            }
            else
            {
                bool release = exiting || !settings.AutomationEnabled || audio == AudioState.Quiet ||
                    !string.Equals(pausedSelection, settings.PlayerId, StringComparison.OrdinalIgnoreCase);
                await CheckOwnedPauseAsync(owner, release, now, exiting);
                return;
            }
        }

        if (exiting || !settings.AutomationEnabled || audio != AudioState.Loud || manuallyResumed || now < nextPauseAttempt)
            return;

        IMediaSession? target = sessions?.FirstOrDefault(session => MatchesPlayer(session.Id, settings.PlayerId) &&
            session.State == Playback.Playing);
        if (target is null)
            return;

        nextPauseAttempt = now + RetryDelay;
        if (await target.TryPauseAsync())
        {
            pausedSession = target;
            pausedSelection = settings.PlayerId;
            pauseSent = now;
            log("Музыка поставлена на паузу.");
        }
        else
        {
            log("Медиасессия не подтвердила паузу. Попытка повторится при наличии звука.");
        }
    }

    public static bool MatchesPlayer(string id, string? selected) => selected is not null
        ? string.Equals(id, selected, StringComparison.OrdinalIgnoreCase)
        : id.Contains("yandex", StringComparison.OrdinalIgnoreCase) && id.Contains("music", StringComparison.OrdinalIgnoreCase);

    private async Task CheckOwnedPauseAsync(IMediaSession owner, bool release, TimeSpan now, bool exiting)
    {
        if (!exiting && now - pauseSent < PauseSettleTime)
            return;

        Playback playback = owner.State;
        if (playback == Playback.Playing)
        {
            manuallyResumed = !release;
            ForgetPause();
            return;
        }
        if (playback == Playback.Unavailable)
        {
            ForgetPause();
            return;
        }
        if (!release || playback != Playback.Paused || (!exiting && now < nextPlayAttempt))
            return;

        nextPlayAttempt = now + RetryDelay;
        if (await owner.TryPlayAsync())
        {
            ForgetPause();
            log("Воспроизведение музыки возобновлено.");
        }
        else
        {
            log("Медиасессия не подтвердила возобновление.");
        }
    }

    private void ForgetPause()
    {
        pausedSession = null;
        pausedSelection = null;
        nextPlayAttempt = default;
    }
}
