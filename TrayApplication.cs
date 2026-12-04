using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace TrulaAutoPause;

internal sealed class TrayApplication : ApplicationContext
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(4);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly AudioGate gate = new();
    private readonly WindowsMedia media = new();
    private readonly MusicAutomation automation = new(AppFiles.Log, WindowsAudio.Open);
    private readonly CancellationTokenSource lifetime = new();
    private readonly ContextMenuStrip menu = new();
    private readonly ToolStripMenuItem automationItem;
    private readonly ToolStripMenuItem playerItem = new() { Enabled = false };
    private readonly TrayIcons trayIcons = new();
    private readonly NotifyIcon icon;
    private readonly GlobalHotkey hotkey;
    private readonly System.Windows.Forms.Timer uiTimer = new() { Interval = 200 };
    private readonly Task automationTask;
    private readonly Task mediaTask;
    private AppSettings settings = AppFiles.Load();
    private CancellationTokenSource? obsConnection;
    private SettingsForm? form;
    private Task<string>? playerTest;
    private string? obsProblem;
    private string? displayedProblem;
    private string? observedProblem;
    private ObsInput? programScene;
    private bool connected;
    private bool mediaOperationFailed;
    private bool exiting;

    public TrayApplication(bool showSettings)
    {
        automationItem = new ToolStripMenuItem("", null, (_, _) => ToggleAutomation());
        menu.Items.Add(automationItem);
        menu.Items.Add(playerItem);
        menu.Items.Add("Переподключиться к OBS", null, (_, _) => { if (!exiting) StartObs(); });
        menu.Items.Add("Настройки", null, (_, _) => ShowSettings());
        menu.Items.Add("Уведомления", null, (_, _) => ShowNotifications());
        menu.Items.Add("Открыть папку с логами", null, (_, _) => OpenLogDirectory());
        menu.Items.Add("Открыть страницу обновлений", null, (_, _) => OpenReleasePage());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, async (_, _) => await ExitAsync());
        icon = new NotifyIcon { ContextMenuStrip = menu };
        icon.DoubleClick += (_, _) => ShowSettings();
        icon.BalloonTipClicked += (_, _) => ShowNotifications();
        hotkey = new GlobalHotkey(ToggleAutomation);
        ConfigureHotkey();

        uiTimer.Tick += (_, _) =>
        {
            RefreshSettingsWindow();
            UpdateTray();
        };
        uiTimer.Start();
        AppFiles.Log("TrulaAutoPause запущена.");
        try
        {
            AppFiles.RepairStartupPath();
        }
        catch (Exception error) when (AppFiles.IsStorageError(error))
        {
            AppFiles.Log($"Не удалось обновить путь автозапуска ({error.GetType().Name}).");
        }
        StartObs();
        icon.Visible = true;
        mediaTask = MediaPolling.RunAsync(media.RefreshAsync, RetryDelay, AppFiles.Log, lifetime.Token);
        automationTask = RunAutomationAsync(lifetime.Token);
        if (showSettings)
            ShowSettings();
    }

    private void ShowSettings(bool showNotifications = false)
    {
        if (exiting)
            return;

        form ??= new SettingsForm(() => settings, ApplySettings, TestPlayerAsync, SetAutomationEnabled, SetProblemNotifications);
        form.Open(showNotifications);
        RefreshSettingsWindow();
    }

    private void ShowNotifications() => ShowSettings(showNotifications: true);

    private void RefreshSettingsWindow() => form?.UpdateLiveStatus(media.Sessions, AutomationStatus(), hotkey.ActiveKey);

    private string? ApplySettings(AppSettings updated)
    {
        AppFiles.Save(updated);
        UseSettings(updated);
        string? problem = ConfigureHotkey();
        UpdateTray();
        RefreshSettingsWindow();
        return problem;
    }

    private void UseSettings(AppSettings updated)
    {
        AppSettings previous = settings;
        settings = updated;
        if (updated.PlayerId != previous.PlayerId || updated.PlaybackMode != previous.PlaybackMode ||
            updated.DuckingProcessPath != previous.DuckingProcessPath)
        {
            mediaOperationFailed = false;
            automation.ClearCommandFailure();
        }
        if (updated.NotifyProblems != previous.NotifyProblems)
            displayedProblem = null;

        if (updated.Endpoint != previous.Endpoint)
            StartObs();
        else if (!updated.Inputs.SequenceEqual(previous.Inputs) || updated.ThresholdDb != previous.ThresholdDb ||
                 updated.TriggerDelayMs != previous.TriggerDelayMs ||
                 updated.AllowsScene(programScene) != previous.AllowsScene(programScene) ||
                 updated.AutomationEnabled != previous.AutomationEnabled)
            gate.Reset(clock.Elapsed);

        UpdateTray();
    }

    private string? ConfigureHotkey()
    {
        if (hotkey.TrySet(settings.ToggleHotkey))
            return null;

        string message = $"Ctrl+Alt+F{settings.ToggleHotkey} занята. Выберите другую клавишу.";
        AppFiles.Log(message);
        return message;
    }

    private void ToggleAutomation() => SetAutomationEnabled(!settings.AutomationEnabled);

    private void SetAutomationEnabled(bool enabled)
    {
        if (!exiting && enabled != settings.AutomationEnabled)
            ApplyQuickSetting(settings with { AutomationEnabled = enabled },
                "Режим автоматики изменён. Не удалось сохранить его для следующего запуска.");
    }

    private void SetProblemNotifications(bool enabled)
    {
        if (!exiting && enabled != settings.NotifyProblems)
            ApplyQuickSetting(settings with { NotifyProblems = enabled },
                "Уведомления настроены. Не удалось сохранить настройку для следующего запуска.");
    }

    private void ApplyQuickSetting(AppSettings updated, string unsavedMessage)
    {
        UseSettings(updated);
        try
        {
            AppFiles.Save(updated);
        }
        catch (Exception error) when (AppFiles.IsStorageError(error))
        {
            ReportStorageProblem(unsavedMessage, error);
        }
        RefreshSettingsWindow();
    }

    private Task<string> TestPlayerAsync(AppSettings preview)
    {
        if (exiting)
            return Task.FromResult("Утилита завершает работу.");
        if (playerTest is { IsCompleted: false } ||
            settings.AutomationEnabled && settings.AllowsScene(programScene) && gate.State(clock.Elapsed, settings) == AudioState.Loud)
            return Task.FromResult("Плеер занят автоматикой. Повторите тест после заказа.");

        playerTest = automation.TestPlayerAsync(preview.PlayerId, media.Sessions, clock.Elapsed, preview);
        return playerTest;
    }

    private void StartObs()
    {
        obsConnection?.Cancel();
        connected = false;
        programScene = null;
        obsProblem = null;
        gate.Reset(clock.Elapsed);
        UpdateTray();

        obsConnection = new CancellationTokenSource();
        _ = MonitorObsAsync(settings.Endpoint, obsConnection);
    }

    private async Task MonitorObsAsync(ObsEndpoint endpoint, CancellationTokenSource connection)
    {
        using (connection)
        {
            CancellationToken token = connection.Token;
            string? lastError = null;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var obs = new ObsConnection();
                        await obs.ConnectAsync(endpoint, token);
                        ObsScenes scenes = await obs.GetScenesAsync(token);
                        token.ThrowIfCancellationRequested();
                        OnScene(scenes.Current);
                        connected = true;
                        obsProblem = null;
                        lastError = null;
                        UpdateTray();
                        AppFiles.Log("Подключено к OBS.");
                        await obs.ListenAsync(OnMeters, token, OnScene);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        connected = false;
                        programScene = null;
                        obsProblem = error is ObsException { AuthenticationError: true }
                            ? "OBS: проверьте пароль" : "OBS не отвечает";
                        gate.Disconnect(clock.Elapsed);
                        UpdateTray();
                        string description = ObsConnection.Describe(error);
                        if (lastError != description)
                            AppFiles.Log(description);
                        lastError = description;
                    }
                    await Task.Delay(RetryDelay, token);
                }
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                // A new connection or application exit owns the tray state now.
            }
        }
    }

    private void OnMeters(JsonElement inputs)
    {
        if (!settings.AllowsScene(programScene))
            return;
        double? level = ObsConnection.FindPeakDb(inputs, settings.Inputs);
        gate.Observe(level, settings.ThresholdDb, clock.Elapsed);
    }

    private void OnScene(ObsInput? scene)
    {
        if (settings.AllowsScene(programScene) != settings.AllowsScene(scene))
            gate.Reset(clock.Elapsed);
        programScene = scene;
    }

    private async Task RunAutomationAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(100, token);
                try
                {
                    TimeSpan now = clock.Elapsed;
                    await automation.TickAsync(settings, gate.State(now, settings), media.Sessions, now,
                        sceneAllowed: !connected || settings.AllowsScene(programScene));
                    mediaOperationFailed = false;
                }
                catch (Exception error)
                {
                    mediaOperationFailed = true;
                    AppFiles.Log($"Медиасессия временно недоступна ({error.GetType().Name}).");
                    await Task.Delay(RetryDelay, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private void UpdateTray()
    {
        automationItem.Text = settings.AutomationEnabled ? "Автоматика: Вкл" : "Автоматика: Выкл";
        automationItem.Checked = settings.AutomationEnabled;
        automationItem.ShortcutKeyDisplayString = hotkey.ActiveKey == 0 ? "" : $"Ctrl+Alt+F{hotkey.ActiveKey}";
        IMediaSession? activePlayer = PlayerSelection.Find(media.Sessions, settings.PlayerId);
        string player = activePlayer is null ? "не найден"
            : settings.PlayerId is null ? "Яндекс Музыка" : activePlayer.Id;
        playerItem.Text = $"Плеер: {(player.Length > 52 ? player[..49] + "…" : player)}";
        string? problem = settings.AutomationEnabled && settings.Inputs.Length != 0 ? FindProblem() : null;

        string tooltip = $"TrulaAutoPause — {problem ?? AutomationStatus()}";
        if (icon.Text != tooltip)
            icon.Text = tooltip;
        TrayState state = !settings.AutomationEnabled ? TrayState.Disabled
            : !connected || problem is not null ? TrayState.Offline
            : !settings.AllowsScene(programScene) ? TrayState.Disabled
            : automation.Effect != ActiveEffect.None ? TrayState.Holding : TrayState.Ready;
        Icon nextIcon = trayIcons[state];
        if (icon.Icon != nextIcon)
            icon.Icon = nextIcon;

        if (problem != observedProblem)
        {
            observedProblem = problem;
            if (problem is not null)
                RecordProblem(problem);
        }
        if (settings.NotifyProblems && icon.Visible && problem is not null && problem != displayedProblem)
            icon.ShowBalloonTip(4000, "TrulaAutoPause", problem, ToolTipIcon.Warning);
        displayedProblem = problem;
    }

    private string AutomationStatus()
    {
        if (!settings.AutomationEnabled)
            return "Автоматика выключена";
        if (!connected)
            return obsProblem ?? "Ожидание OBS…";
        if (!settings.AllowsScene(programScene))
            return programScene is null ? "Ожидание сцены OBS" : "Автоматика отключена на этой сцене";
        if (settings.Inputs.Length == 0)
            return "Выберите источники OBS";
        if (FindProblem() is { } problem)
            return problem;

        AudioReading audio = gate.Read(clock.Elapsed, settings);
        if (automation.Effect != ActiveEffect.None)
        {
            if (audio.Above == false)
                return $"Тишина {Math.Min(audio.Observed.TotalSeconds, settings.ResumeDelaySec):0.0} / {settings.ResumeDelaySec:0.0} с · возврат";
            return automation.Effect == ActiveEffect.Paused ? "Музыка на паузе" : "Музыка приглушена";
        }
        if (automation.ManuallyResumed)
            return "Ручной режим до конца сигнала";
        if (automation.ManuallyPaused)
            return "Плеер на ручной паузе";
        if (audio.Above == true)
        {
            double delay = settings.TriggerDelayMs / 1000d;
            return $"Сигнал выше порога {Math.Min(audio.Observed.TotalSeconds, delay):0.0} / {delay:0.0} с";
        }
        return "Ожидание звука";
    }

    private string? FindProblem()
    {
        if (!connected)
            return obsProblem;
        if (settings.PlayerId is { } id && PlayerSelection.IsBrowser(id))
            return "Выберите десктопный плеер";
        if (automation.DuckingTargetUnavailable)
            return "Выберите аудиоприложение";
        if (mediaOperationFailed || automation.CommandFailed)
            return "Плеер не ответил на команду";
        if (media.Sessions is null)
            return "Медиаслужба Windows недоступна";
        return PlayerSelection.Find(media.Sessions, settings.PlayerId) is null ? "Выбранный плеер не найден" : null;
    }

    private void OpenReleasePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/Fanatat/trulo_vs_yandex/releases/latest")
            {
                UseShellExecute = true
            })?.Dispose();
        }
        catch (Win32Exception error)
        {
            ReportStorageProblem("Не удалось открыть страницу обновлений.", error);
        }
    }

    private void OpenLogDirectory()
    {
        try
        {
            Directory.CreateDirectory(AppFiles.DirectoryPath);
            Process.Start(new ProcessStartInfo(AppFiles.DirectoryPath) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (AppFiles.IsStorageError(error) || error is Win32Exception)
        {
            ReportStorageProblem("Не удалось открыть папку с логами.", error);
        }
    }

    private void ReportStorageProblem(string message, Exception error)
    {
        AppFiles.Log($"{message} ({error.GetType().Name})");
        RecordProblem(message);
        if (settings.NotifyProblems)
            icon.ShowBalloonTip(3000, "TrulaAutoPause", message, ToolTipIcon.Warning);
    }

    private void RecordProblem(string message)
    {
        AppFiles.LogProblem(message);
        form?.RefreshProblemHistory();
    }

    private async Task ExitAsync()
    {
        if (exiting)
            return;

        exiting = true;
        form?.CloseForExit();
        obsConnection?.Cancel();
        lifetime.Cancel();
        uiTimer.Stop();
        try
        {
            await Task.WhenAll(automationTask, mediaTask, playerTest ?? Task.FromResult(""));
            await automation.TickAsync(settings, AudioState.Quiet, media.Sessions, clock.Elapsed, exiting: true);
        }
        catch (Exception error)
        {
            AppFiles.Log($"Не удалось завершить работу с медиасессией ({error.GetType().Name}).");
        }
        finally
        {
            AppFiles.Log("TrulaAutoPause завершила работу.");
            icon.Visible = false;
            ExitThread();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            uiTimer.Dispose();
            form?.CloseForExit();
            hotkey.Dispose();
            icon.Dispose();
            trayIcons.Dispose();
            menu.Dispose();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
