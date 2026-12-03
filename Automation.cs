namespace TrulaAutoPause;

internal enum AudioState { Waiting, Loud, Quiet }

internal sealed class AudioGate
{
    private static readonly TimeSpan MaxSampleGap = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan SignalLossGrace = TimeSpan.FromSeconds(6);
    private TimeSpan? lastSample;
    private TimeSpan? disconnectedAt;
    private TimeSpan since;
    private bool loud;

    public void Observe(double? level, int thresholdDb, TimeSpan now)
    {
        bool above = level > thresholdDb;
        if (lastSample is null || now - lastSample.Value > MaxSampleGap || loud != above)
            since = now;
        lastSample = now;
        disconnectedAt = null;
        loud = above;
    }

    public void Disconnect(TimeSpan now)
    {
        TimeSpan lastExpected = lastSample + MaxSampleGap ?? now;
        disconnectedAt ??= lastExpected < now ? lastExpected : now;
        lastSample = null;
    }

    public void Reset(TimeSpan now)
    {
        lastSample = null;
        disconnectedAt = now;
    }

    public AudioState State(TimeSpan now, AppSettings settings)
    {
        if (lastSample is not { } latest || now - latest > MaxSampleGap)
        {
            TimeSpan? signalLostAt = disconnectedAt ?? lastSample + MaxSampleGap;
            return signalLostAt is { } lost && now - lost >= SignalLossGrace ? AudioState.Quiet : AudioState.Waiting;
        }

        TimeSpan observed = latest - since;
        if (loud)
            return observed >= TimeSpan.FromMilliseconds(settings.TriggerDelayMs) ? AudioState.Loud : AudioState.Waiting;

        return observed >= TimeSpan.FromSeconds(settings.ResumeDelaySec) ? AudioState.Quiet : AudioState.Waiting;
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
