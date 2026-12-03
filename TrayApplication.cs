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
    private readonly MusicAutomation automation = new(AppFiles.Log);
    private readonly CancellationTokenSource lifetime = new();
    private readonly ContextMenuStrip menu = new();
    private readonly ToolStripMenuItem automationItem;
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
    private bool connected;
    private bool mediaOperationFailed;
    private bool exiting;

    public TrayApplication(bool showSettings)
    {
        automationItem = new ToolStripMenuItem("", null, (_, _) => ToggleAutomation());
        menu.Items.Add(automationItem);
        menu.Items.Add("Настройки", null, (_, _) => ShowSettings());
        menu.Items.Add("Открыть папку с логами", null, (_, _) => OpenLogDirectory());
        menu.Items.Add("Открыть страницу обновлений", null, (_, _) => OpenReleasePage());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, async (_, _) => await ExitAsync());
        icon = new NotifyIcon { ContextMenuStrip = menu };
        icon.DoubleClick += (_, _) => ShowSettings();
        hotkey = new GlobalHotkey(ToggleAutomation);
        ConfigureHotkey();

        uiTimer.Tick += (_, _) =>
        {
            form?.UpdateLiveStatus(media.Sessions);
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

    private void ShowSettings()
    {
        if (exiting)
            return;

        form ??= new SettingsForm(() => settings, ApplySettings, TestPlayerAsync);
        form.Show();
        form.UpdateLiveStatus(media.Sessions);
        form.Activate();
    }

    private string? ApplySettings(AppSettings updated)
    {
        AppFiles.Save(updated);
        UseSettings(updated);
        string? problem = ConfigureHotkey();
        UpdateTray();
        return problem;
    }

    private void UseSettings(AppSettings updated)
    {
        AppSettings previous = settings;
        settings = updated;
        if (!string.Equals(updated.PlayerId, previous.PlayerId, StringComparison.OrdinalIgnoreCase))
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

    private void ToggleAutomation()
    {
        if (exiting)
            return;

        UseSettings(settings with { AutomationEnabled = !settings.AutomationEnabled });
        try
        {
            AppFiles.Save(settings);
        }
        catch (Exception error) when (AppFiles.IsStorageError(error))
        {
            ReportStorageProblem("Режим автоматики изменён. Не удалось сохранить его для следующего запуска.", error);
        }
    }

    private Task<string> TestPlayerAsync(string? selected)
    {
        if (exiting)
            return Task.FromResult("Утилита завершает работу.");
        if (playerTest is { IsCompleted: false } ||
            settings.AutomationEnabled && gate.State(clock.Elapsed, settings) == AudioState.Loud)
            return Task.FromResult("Плеер занят автоматикой. Повторите тест после заказа.");

        playerTest = automation.TestPlayerAsync(selected, media.Sessions, clock.Elapsed);
        return playerTest;
    }

    private void StartObs()
    {
        obsConnection?.Cancel();
        connected = false;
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
                        token.ThrowIfCancellationRequested();
                        connected = true;
                        obsProblem = null;
                        lastError = null;
                        UpdateTray();
                        AppFiles.Log("Подключено к OBS.");
                        await obs.ListenAsync(OnMeters, token);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        connected = false;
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
        double? level = ObsConnection.FindPeakDb(inputs, settings.Inputs);
        gate.Observe(level, settings.ThresholdDb, clock.Elapsed);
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
                    await automation.TickAsync(settings, gate.State(now, settings), media.Sessions, now);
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
        automationItem.Text = settings.AutomationEnabled ? "Автоматика: Вкл" : "Автоматика: Пауза";
        automationItem.Checked = settings.AutomationEnabled;
        automationItem.ShortcutKeyDisplayString = hotkey.ActiveKey == 0 ? "" : $"Ctrl+Alt+F{hotkey.ActiveKey}";
        string? problem = settings.AutomationEnabled && settings.Inputs.Length != 0 ? FindProblem() : null;

        string status = !settings.AutomationEnabled ? "Автоматика на паузе"
            : problem ?? (!connected ? "Ожидание OBS…" : settings.Inputs.Length == 0 ? "Выберите источники OBS" : "Подключено к OBS");
        string tooltip = $"TrulaAutoPause — {status}";
        if (icon.Text != tooltip)
            icon.Text = tooltip;
        Icon nextIcon = !settings.AutomationEnabled ? SystemIcons.Application
            : problem is not null || !connected ? SystemIcons.Warning : SystemIcons.Information;
        if (icon.Icon != nextIcon)
            icon.Icon = nextIcon;

        if (settings.NotifyProblems && icon.Visible && problem is not null && problem != displayedProblem)
            icon.ShowBalloonTip(4000, "TrulaAutoPause", problem, ToolTipIcon.Warning);
        displayedProblem = problem;
    }

    private string? FindProblem()
    {
        if (!connected)
            return obsProblem;
        if (settings.PlayerId is { } id && PlayerSelection.IsBrowser(id))
            return "Выберите десктопный плеер";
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
        icon.ShowBalloonTip(3000, "TrulaAutoPause", message, ToolTipIcon.Warning);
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
            form?.Dispose();
            hotkey.Dispose();
            icon.Dispose();
            menu.Dispose();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
