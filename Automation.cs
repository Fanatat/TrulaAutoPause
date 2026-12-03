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

internal static class PlayerSelection
{
    private static readonly string[] BrowserIdentifiers =
        ["chrome", "chromium", "msedge", "microsoftedge", "firefox", "opera", "brave", "vivaldi", "browser",
         "librewolf", "waterfox", "thebrowsercompany"];

    public static bool IsBrowser(string id) =>
        BrowserIdentifiers.Any(browser => id.Contains(browser, StringComparison.OrdinalIgnoreCase));

    public static IMediaSession? Find(IReadOnlyList<IMediaSession>? sessions, string? selected)
    {
        IMediaSession? match = null;
        foreach (IMediaSession session in sessions ?? [])
        {
            if (IsBrowser(session.Id) || !Matches(session.Id, selected))
                continue;
            if (match is not null)
                return null; // An application ID does not distinguish simultaneous sessions.
            match = session;
        }
        return match;
    }

    private static bool Matches(string id, string? selected) => selected is not null
        ? string.Equals(id, selected, StringComparison.OrdinalIgnoreCase)
        : id.Contains("yandex", StringComparison.OrdinalIgnoreCase) && id.Contains("music", StringComparison.OrdinalIgnoreCase);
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
    private bool playerBusy;
    private bool resumeAfterTest;

    public bool CommandFailed { get; private set; }

    public void ClearCommandFailure() => CommandFailed = false;

    public async Task TickAsync(AppSettings settings, AudioState audio, IReadOnlyList<IMediaSession>? sessions,
        TimeSpan now, bool exiting = false)
    {
        if (playerBusy)
            return;
        playerBusy = true;
        try
        {
            await UpdatePlayerAsync(settings, audio, sessions, now, exiting);
        }
        finally
        {
            playerBusy = false;
        }
    }

    public async Task<string> TestPlayerAsync(string? selected, IReadOnlyList<IMediaSession>? sessions, TimeSpan now)
    {
        if (playerBusy || pausedSession is not null)
            return "Плеер занят автоматикой. Повторите тест после заказа.";

        playerBusy = true;
        try
        {
            IMediaSession? target = PlayerSelection.Find(sessions, selected);
            if (target is null)
                return "Плеер не найден. Запустите трек в десктопном приложении и проверьте выбор.";
            if (target.State != Playback.Playing)
                return "Включите трек в выбранном плеере и повторите тест.";
            if (!await target.TryPauseAsync())
                return "Плеер отклонил команду паузы.";

            RememberPause(target, selected, now);
            resumeAfterTest = true;
            await Task.Delay(TimeSpan.FromMilliseconds(650));

            Playback playback = target.State;
            for (int attempt = 0; playback == Playback.Playing && attempt < 6; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150));
                playback = target.State;
            }
            if (playback == Playback.Playing || playback == Playback.Unavailable)
            {
                ForgetPause();
                return "Плеер не подтвердил паузу. Проверьте выбранное приложение.";
            }
            if (playback != Playback.Paused || !await target.TryPlayAsync())
                return "Плеер пока не подтвердил возврат музыки.";

            ForgetPause();
            CommandFailed = false;
            return "Плеер прошёл тест. Музыка продолжена.";
        }
        catch (Exception error)
        {
            log($"Ошибка проверки плеера ({error.GetType().Name}).");
            return "Плеер не ответил на тест. Проверьте, что приложение открыто.";
        }
        finally
        {
            playerBusy = false;
        }
    }

    private async Task UpdatePlayerAsync(AppSettings settings, AudioState audio, IReadOnlyList<IMediaSession>? sessions,
        TimeSpan now, bool exiting)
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
                bool release = exiting || resumeAfterTest || !settings.AutomationEnabled || audio == AudioState.Quiet ||
                    !string.Equals(pausedSelection, settings.PlayerId, StringComparison.OrdinalIgnoreCase);
                await CheckOwnedPauseAsync(owner, release, now, exiting);
                return;
            }
        }

        if (exiting || !settings.AutomationEnabled || audio != AudioState.Loud || manuallyResumed || now < nextPauseAttempt)
            return;

        IMediaSession? target = PlayerSelection.Find(sessions, settings.PlayerId);
        if (target?.State != Playback.Playing)
            return;

        nextPauseAttempt = now + RetryDelay;
        CommandFailed = !await target.TryPauseAsync();
        if (!CommandFailed)
        {
            RememberPause(target, settings.PlayerId, now);
            log("Музыка поставлена на паузу.");
        }
        else
        {
            log("Медиасессия не подтвердила паузу. Попытка повторится при наличии звука.");
        }
    }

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
        CommandFailed = !await owner.TryPlayAsync();
        if (!CommandFailed)
        {
            ForgetPause();
            log("Воспроизведение музыки возобновлено.");
        }
        else
        {
            log("Медиасессия не подтвердила возобновление.");
        }
    }

    private void RememberPause(IMediaSession target, string? selection, TimeSpan now)
    {
        pausedSession = target;
        pausedSelection = selection;
        pauseSent = now;
    }

    private void ForgetPause()
    {
        pausedSession = null;
        pausedSelection = null;
        nextPlayAttempt = default;
        resumeAfterTest = false;
    }
}
