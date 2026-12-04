namespace TrulaAutoPause;

internal enum AudioState { Waiting, Loud, Quiet }
internal readonly record struct AudioReading(AudioState State, bool? Above, TimeSpan Observed);
internal enum ActiveEffect { None, Paused, Ducked }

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

    public AudioReading Read(TimeSpan now, AppSettings settings)
    {
        if (lastSample is not { } latest || now - latest > MaxSampleGap)
        {
            TimeSpan? signalLostAt = disconnectedAt ?? lastSample + MaxSampleGap;
            AudioState state = signalLostAt is { } lost && now - lost >= SignalLossGrace
                ? AudioState.Quiet : AudioState.Waiting;
            return new AudioReading(state, null, TimeSpan.Zero);
        }

        TimeSpan observed = latest - since;
        if (loud)
        {
            AudioState state = observed >= TimeSpan.FromMilliseconds(settings.TriggerDelayMs)
                ? AudioState.Loud : AudioState.Waiting;
            return new AudioReading(state, true, observed);
        }

        AudioState quiet = observed >= TimeSpan.FromSeconds(settings.ResumeDelaySec) ? AudioState.Quiet : AudioState.Waiting;
        return new AudioReading(quiet, false, observed);
    }

    public AudioState State(TimeSpan now, AppSettings settings) => Read(now, settings).State;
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

internal sealed class MusicAutomation(Action<string> log, Func<string, string?, DuckingLease?>? openAudio = null)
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
    private DuckingLease? ducking;
    private IMediaSession? duckedSession;
    private string? duckedSelection;
    private string? duckedPath;
    private int duckedPercent;

    public bool CommandFailed { get; private set; }
    public bool DuckingTargetUnavailable { get; private set; }
    public bool ManuallyResumed => manuallyResumed;
    public bool ManuallyPaused { get; private set; }
    public ActiveEffect Effect => ducking is not null ? ActiveEffect.Ducked
        : pausedSession is not null ? ActiveEffect.Paused : ActiveEffect.None;

    public void ClearCommandFailure()
    {
        CommandFailed = false;
        DuckingTargetUnavailable = false;
    }

    public async Task TickAsync(AppSettings settings, AudioState audio, IReadOnlyList<IMediaSession>? sessions,
        TimeSpan now, bool exiting = false, bool sceneAllowed = true)
    {
        if (playerBusy)
            return;
        playerBusy = true;
        try
        {
            await UpdatePlayerAsync(settings, audio, sessions, now, exiting, sceneAllowed);
        }
        finally
        {
            playerBusy = false;
        }
    }

    public async Task<string> TestPlayerAsync(string? selected, IReadOnlyList<IMediaSession>? sessions, TimeSpan now,
        AppSettings? preview = null)
    {
        if (playerBusy || Effect != ActiveEffect.None)
            return "Плеер занят автоматикой. Повторите тест после заказа.";

        playerBusy = true;
        try
        {
            IMediaSession? target = PlayerSelection.Find(sessions, selected);
            if (target is null)
                return "Плеер не найден. Запустите трек в десктопном приложении и проверьте выбор.";
            if (target.State != Playback.Playing)
                return "Включите трек в выбранном плеере и повторите тест.";
            if (preview is { PlaybackMode: PlaybackMode.Duck })
                return await TestDuckingAsync(target, preview);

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

    private async Task<string> TestDuckingAsync(IMediaSession target, AppSettings settings)
    {
        using DuckingLease? lease = openAudio?.Invoke(target.Id, settings.DuckingProcessPath);
        if (lease is null)
            return "Аудиосессия плеера не найдена. Выберите аудиоприложение при играющем треке.";

        try
        {
            await lease.FadeAsync(settings.DuckingPercent);
            await Task.Delay(350);
        }
        finally
        {
            await lease.RestoreAsync();
        }
        ClearCommandFailure();
        return "Тест приглушения завершён. Громкость восстановлена.";
    }

    private async Task UpdatePlayerAsync(AppSettings settings, AudioState audio, IReadOnlyList<IMediaSession>? sessions,
        TimeSpan now, bool exiting, bool sceneAllowed)
    {
        bool enabled = !exiting && settings.AutomationEnabled && sceneAllowed;
        if (audio == AudioState.Quiet || !enabled)
        {
            manuallyResumed = false;
            ManuallyPaused = false;
            nextPauseAttempt = now;
        }

        if (ducking is not null)
        {
            bool release = !enabled || audio == AudioState.Quiet || settings.PlaybackMode != PlaybackMode.Duck ||
                !string.Equals(duckedSelection, settings.PlayerId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(duckedPath, settings.DuckingProcessPath, StringComparison.OrdinalIgnoreCase) ||
                duckedPercent != settings.DuckingPercent ||
                (sessions is not null && !sessions.Contains(duckedSession!));
            if (release)
            {
                await ReleaseDuckingAsync();
            }
            else if (duckedSession?.State != Playback.Playing)
            {
                manuallyResumed = true;
                await ReleaseDuckingAsync();
            }
            return;
        }

        if (pausedSession is { } owner)
        {
            if (sessions is not null && !sessions.Contains(owner))
            {
                ForgetPause();
            }
            else
            {
                bool release = !enabled || resumeAfterTest || settings.PlaybackMode != PlaybackMode.Pause || audio == AudioState.Quiet ||
                    !string.Equals(pausedSelection, settings.PlayerId, StringComparison.OrdinalIgnoreCase);
                await CheckOwnedPauseAsync(owner, release, now, exiting);
                return;
            }
        }

        if (!enabled || audio != AudioState.Loud || manuallyResumed || now < nextPauseAttempt)
            return;

        IMediaSession? target = PlayerSelection.Find(sessions, settings.PlayerId);
        Playback? playback = target?.State;
        if (ManuallyPaused && playback == Playback.Playing)
        {
            ManuallyPaused = false;
            manuallyResumed = true;
            return;
        }
        ManuallyPaused = playback == Playback.Paused;
        if (playback != Playback.Playing || target is null)
            return;

        nextPauseAttempt = now + RetryDelay;
        if (settings.PlaybackMode == PlaybackMode.Duck)
        {
            await StartDuckingAsync(target, settings);
            return;
        }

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

    private async Task StartDuckingAsync(IMediaSession target, AppSettings settings)
    {
        ducking = openAudio?.Invoke(target.Id, settings.DuckingProcessPath);
        DuckingTargetUnavailable = ducking is null;
        CommandFailed = DuckingTargetUnavailable;
        if (ducking is null)
            return;

        duckedSession = target;
        duckedSelection = settings.PlayerId;
        duckedPath = settings.DuckingProcessPath;
        duckedPercent = settings.DuckingPercent;
        try
        {
            await ducking.FadeAsync(duckedPercent);
            log("Громкость плеера приглушена.");
        }
        catch
        {
            await ReleaseDuckingAsync();
            throw;
        }
    }

    private async Task ReleaseDuckingAsync()
    {
        using DuckingLease? lease = ducking;
        try
        {
            if (lease is not null)
                await lease.RestoreAsync();
        }
        finally
        {
            ducking = null;
            duckedSession = null;
        }
        log("Громкость плеера восстановлена.");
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
