using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace TrulaAutoPause;

internal sealed class TrayApplication : ApplicationContext
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(4);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly AudioGate gate = new();
    private readonly WindowsMedia media = new(AppFiles.Log);
    private readonly MusicAutomation automation = new(AppFiles.Log);
    private readonly CancellationTokenSource lifetime = new();
    private readonly ContextMenuStrip menu = new();
    private readonly ToolStripMenuItem automationItem;
    private readonly NotifyIcon icon;
    private readonly System.Windows.Forms.Timer uiTimer = new() { Interval = 200 };
    private readonly Task automationTask;
    private readonly Task mediaTask;
    private AppSettings settings = AppFiles.Load();
    private CancellationTokenSource? obsConnection;
    private SettingsForm? form;
    private bool connected;
    private bool exiting;

    public TrayApplication(bool showSettings)
    {
        automationItem = new ToolStripMenuItem("", null, (_, _) => ToggleAutomation());
        menu.Items.Add(automationItem);
        menu.Items.Add("Настройки", null, (_, _) => ShowSettings());
        menu.Items.Add("Открыть папку с логами", null, (_, _) => OpenLogDirectory());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, async (_, _) => await ExitAsync());
        icon = new NotifyIcon { ContextMenuStrip = menu };
        icon.DoubleClick += (_, _) => ShowSettings();
        UpdateTray();
        icon.Visible = true;

        uiTimer.Tick += (_, _) => form?.UpdatePlayers(media.Sessions);
        uiTimer.Start();
        AppFiles.Log("TrulaAutoPause запущена.");
        StartObs();
        mediaTask = RefreshMediaAsync(lifetime.Token);
        automationTask = RunAutomationAsync(lifetime.Token);
        if (showSettings)
            ShowSettings();
    }

    private void ShowSettings()
    {
        if (exiting)
            return;

        form ??= new SettingsForm(() => settings, ApplySettings);
        form.UpdatePlayers(media.Sessions);
        form.Show();
        form.Activate();
    }

    private void ApplySettings(AppSettings updated)
    {
        AppFiles.Save(updated);
        AppSettings previous = settings;
        settings = updated;

        if (updated.Endpoint != previous.Endpoint)
            StartObs();
        else if (updated.Input != previous.Input || updated.ThresholdDb != previous.ThresholdDb ||
                 updated.AutomationEnabled != previous.AutomationEnabled)
            gate.Reset(clock.Elapsed);

        UpdateTray();
    }

    private void ToggleAutomation()
    {
        try
        {
            ApplySettings(settings with { AutomationEnabled = !settings.AutomationEnabled });
        }
        catch (Exception error) when (AppFiles.IsStorageError(error))
        {
            ReportStorageProblem("Не удалось сохранить состояние автоматики.", error);
        }
    }

    private void StartObs()
    {
        obsConnection?.Cancel();
        connected = false;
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
                        lastError = null;
                        UpdateTray();
                        AppFiles.Log("Подключено к OBS.");
                        await obs.ListenAsync(OnMeters, token);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        connected = false;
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
        double? level = ObsConnection.FindPeakDb(inputs, settings.Input);
        gate.Observe(level, settings.ThresholdDb, clock.Elapsed);
    }

    private async Task RefreshMediaAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await media.RefreshAsync(token);
                await Task.Delay(RetryDelay, token);
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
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
                }
                catch (Exception error)
                {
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
        icon.Text = !settings.AutomationEnabled ? "TrulaAutoPause — Автоматика на паузе"
            : connected ? "TrulaAutoPause — Подключено к OBS" : "TrulaAutoPause — Ожидание OBS...";
        icon.Icon = !settings.AutomationEnabled ? SystemIcons.Application
            : connected ? SystemIcons.Information : SystemIcons.Warning;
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
            await Task.WhenAll(automationTask, mediaTask);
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
            icon.Dispose();
            menu.Dispose();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
