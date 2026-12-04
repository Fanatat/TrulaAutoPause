using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media.Animation;
using System.Windows.Forms.Integration;
using System.Windows.Interop;
using System.Windows.Media;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfCanvas = System.Windows.Controls.Canvas;
using WpfListBox = System.Windows.Controls.ListBox;

namespace TrulaAutoPause;

internal sealed partial class SettingsForm : Window
{
    private const string ObsHelp = "Включите сервер в OBS через «Инструменты → Настройки сервера WebSocket».";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(4);
    private readonly Func<AppSettings> currentSettings;
    private readonly Func<AppSettings, string?> saveSettings;
    private readonly Func<AppSettings, Task<string>> checkPlayer;
    private CancellationTokenSource? previewConnection;
    private long? lastMeterUpdate;
    private double? lastLevel;
    private string[] playerIds = [];
    private int registeredHotkey;
    private bool audioScanInProgress;
    private bool passwordEdited;
    private bool passwordShown;
    private bool closingForExit;

    public SettingsForm(Func<AppSettings> currentSettings, Func<AppSettings, string?> saveSettings,
        Func<AppSettings, Task<string>> checkPlayer, Action<bool> setAutomationEnabled, Action<bool> setProblemNotifications)
    {
        this.currentSettings = currentSettings;
        this.saveSettings = saveSettings;
        this.checkPlayer = checkPlayer;
        InitializeComponent();
        Height = Math.Min(Height, Math.Max(MinHeight, SystemParameters.WorkArea.Height - 16));
        ElementHost.EnableModelessKeyboardInterop(this);

        AppSettings settings = currentSettings();
        host.Text = settings.Host;
        port.Text = settings.Port.ToString(CultureInfo.InvariantCulture);
        tls.IsChecked = settings.UseTls;
        password.Password = settings.Password;
        threshold.Value = settings.ThresholdDb;
        resume.Value = settings.ResumeDelaySec;
        trigger.Text = settings.TriggerDelayMs.ToString(CultureInfo.InvariantCulture);
        automationToggle.IsChecked = settings.AutomationEnabled;
        notifications.IsChecked = settings.NotifyProblems;
        sceneMode.Items.Add(new Option<SceneFilter>(SceneFilter.All, "Все сцены"));
        sceneMode.Items.Add(new Option<SceneFilter>(SceneFilter.AllowList, "Только отмеченные"));
        sceneMode.Items.Add(new Option<SceneFilter>(SceneFilter.BlockList, "Кроме отмеченных"));
        sceneMode.SelectedIndex = (int)settings.SceneFilter;
        playbackMode.Items.Add(new Option<PlaybackMode>(PlaybackMode.Pause, "Пауза"));
        playbackMode.Items.Add(new Option<PlaybackMode>(PlaybackMode.Duck, "Плавное приглушение"));
        playbackMode.SelectedIndex = (int)settings.PlaybackMode;
        duckVolume.Value = settings.DuckingPercent;
        FillAudioApps([], settings.DuckingProcessPath);
        FillChoices(scenes, [], settings.Scenes);
        scenes.IsEnabled = SelectedSceneFilter != SceneFilter.All;
        duckOptions.Visibility = SelectedMode == PlaybackMode.Duck ? Visibility.Visible : Visibility.Collapsed;
        tabs.SelectedItem = settings.Inputs.Length == 0 ? connectionTab : signalTab;
        hotkeys.Items.Add(new HotkeyChoice(0));
        for (int functionKey = 8; functionKey <= 11; functionKey++)
            hotkeys.Items.Add(new HotkeyChoice(functionKey));
        hotkeys.SelectedIndex = settings.ToggleHotkey == 0 ? 0 : settings.ToggleHotkey - 7;
        UpdateSliderLabels();
        FillInputs([], settings.Inputs);
        FillPlayers([], settings.PlayerId);
        SetConnectionStatus(ConnectionState.Idle, "Введите параметры OBS и проверьте подключение.");

        try
        {
            startup.IsChecked = AppFiles.StartsWithWindows();
        }
        catch (Exception error) when (AppFiles.IsStorageError(error))
        {
            saveStatus.Text = "Не удалось прочитать настройку автозапуска Windows.";
        }

        host.TextChanged += (_, _) => EndpointChanged();
        port.TextChanged += (_, _) => EndpointChanged();
        tls.Checked += (_, _) => EndpointChanged();
        tls.Unchecked += (_, _) => EndpointChanged();
        password.PasswordChanged += (_, _) =>
        {
            if (!passwordShown)
                OnPasswordEdited();
        };
        visiblePassword.TextChanged += (_, _) =>
        {
            if (passwordShown)
                OnPasswordEdited();
        };
        inputs.SelectionChanged += (_, _) => UpdateMeter(null);
        automationToggle.Checked += (_, _) => setAutomationEnabled(true);
        automationToggle.Unchecked += (_, _) => setAutomationEnabled(false);
        notifications.Checked += (_, _) => setProblemNotifications(true);
        notifications.Unchecked += (_, _) => setProblemNotifications(false);
        hotkeys.SelectionChanged += (_, _) => UpdateShortcutStatus(currentSettings());
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != System.Windows.Input.Key.Escape || !notificationsPage.IsVisible)
                return;
            ReturnFromNotifications();
            args.Handled = true;
        };
        sceneMode.SelectionChanged += (_, _) => scenes.IsEnabled = SelectedSceneFilter != SceneFilter.All;
        playbackMode.SelectionChanged += async (_, _) =>
        {
            bool ducking = SelectedMode == PlaybackMode.Duck;
            duckOptions.Visibility = ducking ? Visibility.Visible : Visibility.Collapsed;
            if (ducking)
                await RefreshAudioAppsAsync();
        };
        duckVolume.ValueChanged += (_, _) => UpdateSliderLabels();
        meterFrame.SizeChanged += (_, _) => DrawMeter();
        tabs.SelectionChanged += (_, args) =>
        {
            if (ReferenceEquals(args.Source, tabs) && tabs.Template.FindName("PART_SelectedContentHost", tabs) is FrameworkElement page)
                page.BeginAnimation(OpacityProperty, new DoubleAnimation(.25, 1, TimeSpan.FromMilliseconds(145)));
        };
        threshold.ValueChanged += (_, _) => UpdateSliderLabels();
        resume.ValueChanged += (_, _) => UpdateSliderLabels();
        Deactivated += (_, _) => SetPasswordVisibility(false);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && !closingForExit)
            {
                StartPreview();
                if (SelectedMode == PlaybackMode.Duck)
                    _ = RefreshAudioAppsAsync();
            }
            else
            {
                SetPasswordVisibility(false);
                StopPreview();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr handle = new WindowInteropHelper(this).Handle;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        System.Drawing.Rectangle workArea = Screen.FromHandle(handle).WorkingArea;
        double availableHeight = workArea.Height / scale;
        if (Height > availableHeight - 16)
        {
            Height = Math.Max(MinHeight, availableHeight - 16);
            Top = workArea.Top / scale + Math.Max(0, (availableHeight - Height) / 2);
        }
    }

    public void Open(bool showNotifications)
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        if (showNotifications)
            OpenNotifications();
        else if (notificationsPage.IsVisible)
            ReturnFromNotifications();
        Activate();
    }

    public void UpdateLiveStatus(IReadOnlyList<IMediaSession>? sessions, string status, int activeHotkey)
    {
        if (!IsVisible)
            return;
        AppSettings settings = currentSettings();
        automationToggle.IsChecked = settings.AutomationEnabled;
        notifications.IsChecked = settings.NotifyProblems;
        liveStatus.Text = settings.AutomationEnabled ? status : "";
        registeredHotkey = activeHotkey;
        UpdateShortcutStatus(settings);
        if (lastMeterUpdate is { } updated && Stopwatch.GetElapsedTime(updated) >= TimeSpan.FromMilliseconds(750))
            UpdateMeter(null);
        if (players.IsDropDownOpen || sessions is null)
            return;

        string[] ids = sessions.Select(session => session.Id).Where(id => !PlayerSelection.IsBrowser(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.SequenceEqual(playerIds, StringComparer.OrdinalIgnoreCase))
            return;

        playerIds = ids;
        FillPlayers(ids, SelectedPlayer);
    }

    private void OpenNotifications()
    {
        SetPasswordVisibility(false);
        tabs.Visibility = Visibility.Collapsed;
        notificationsPage.Visibility = Visibility.Visible;
        saveButton.Visibility = Visibility.Collapsed;
        RefreshProblemHistory();
        notificationsBack.Focus();
    }

    public void RefreshProblemHistory()
    {
        if (!notificationsPage.IsVisible)
            return;

        ProblemNotice[] recent = AppFiles.ReadRecentProblems();
        problemHistory.ItemsSource = recent;
        noProblems.Visibility = recent.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowNotificationsPage(object sender, RoutedEventArgs e) => OpenNotifications();

    private void CloseNotificationsPage(object sender, RoutedEventArgs e) => ReturnFromNotifications();

    private void ReturnFromNotifications()
    {
        notificationsPage.Visibility = Visibility.Collapsed;
        saveButton.Visibility = Visibility.Visible;
        tabs.Visibility = Visibility.Visible;
        notificationsEntry.Focus();
    }

    private int SelectedHotkey => (hotkeys.SelectedItem as HotkeyChoice)?.FunctionKey ?? 0;

    private void UpdateShortcutStatus(AppSettings settings)
    {
        string status = SelectedHotkey != settings.ToggleHotkey ? "Применится после сохранения."
            : settings.ToggleHotkey == 0 ? ""
            : registeredHotkey == settings.ToggleHotkey ? "Работает и в трее."
            : "Сочетание занято. Выберите другое.";
        if (shortcutStatus.Text != status)
            shortcutStatus.Text = status;
        shortcutStatus.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public void CloseForExit()
    {
        if (closingForExit)
            return;

        closingForExit = true;
        SetPasswordVisibility(false);
        StopPreview();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closingForExit)
            return;

        e.Cancel = true;
        // Defer changing the visibility until WPF finishes handling the close request.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!closingForExit)
                Hide();
        }));
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void ToggleMaximized(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseSettings(object sender, RoutedEventArgs e) => Hide();

    private void TogglePassword(object sender, RoutedEventArgs e)
    {
        SetPasswordVisibility(!passwordShown);
        if (passwordShown)
        {
            visiblePassword.Focus();
            visiblePassword.CaretIndex = visiblePassword.Text.Length;
        }
        else
        {
            password.Focus();
        }
    }

    private void SetPasswordVisibility(bool show)
    {
        if (show == passwordShown)
            return;

        if (show)
        {
            visiblePassword.Text = password.Password;
            passwordShown = true;
        }
        else
        {
            password.Password = visiblePassword.Text;
            passwordShown = false;
            visiblePassword.Clear();
        }
        visiblePassword.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        password.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        eyeSlash.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        string label = show ? "Скрыть пароль" : "Показать пароль";
        revealPassword.ToolTip = label;
        AutomationProperties.SetName(revealPassword, label);
    }

    private void OnPasswordEdited()
    {
        passwordEdited = true;
        EndpointChanged();
    }

    private ObsEndpoint ReadEndpoint()
    {
        if (!TryReadNumber(port.Text, 1, 65_535, out int portNumber))
            throw new ObsException("Введите порт OBS от 1 до 65535.");
        string entered = passwordShown ? visiblePassword.Text : password.Password;
        return new ObsEndpoint(host.Text.Trim(), portNumber, entered, tls.IsChecked == true);
    }

    private ObsInput[] SelectedInputs => inputs.SelectedItems.Cast<InputChoice>().Select(choice => choice.Input).ToArray();
    private ObsInput[] SelectedScenes => scenes.SelectedItems.Cast<InputChoice>().Select(choice => choice.Input).ToArray();
    private string? SelectedPlayer => (players.SelectedItem as PlayerChoice)?.Id;
    private SceneFilter SelectedSceneFilter => (sceneMode.SelectedItem as Option<SceneFilter>)?.Value ?? SceneFilter.All;
    private PlaybackMode SelectedMode => (playbackMode.SelectedItem as Option<PlaybackMode>)?.Value ?? PlaybackMode.Pause;
    private string? SelectedAudioPath => (audioApps.SelectedItem as AudioApplication)?.Path is { Length: > 0 } path ? path : null;

    private void StepTrigger(object sender, RoutedEventArgs e)
    {
        var button = (WpfButton)sender;
        int.TryParse(trigger.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delay);
        int step = int.Parse((string)button.Tag, CultureInfo.InvariantCulture);
        trigger.Text = Math.Clamp((long)delay + step, 1, 10_000).ToString(CultureInfo.InvariantCulture);
    }

    private async void CheckPlayer(object sender, RoutedEventArgs e)
    {
        testPlayer.IsEnabled = false;
        playerStatus.Visibility = Visibility.Visible;
        playerStatus.Text = "Проверка выбранного действия…";
        try
        {
            playerStatus.Text = await checkPlayer(currentSettings() with
            {
                PlayerId = SelectedPlayer,
                PlaybackMode = SelectedMode,
                DuckingPercent = (int)duckVolume.Value,
                DuckingProcessPath = SelectedAudioPath
            });
        }
        finally
        {
            testPlayer.IsEnabled = true;
        }
    }

    private async void RefreshAudio(object sender, RoutedEventArgs e) => await RefreshAudioAppsAsync();

    private async Task RefreshAudioAppsAsync()
    {
        if (audioScanInProgress)
            return;

        audioScanInProgress = true;
        try
        {
            AudioApplication[] applications = await Task.Run(WindowsAudio.FindActiveApplications);
            if (!closingForExit)
                FillAudioApps(applications, SelectedAudioPath);
        }
        catch (Exception error)
        {
            AppFiles.Log($"Не удалось перечислить аудиоприложения ({error.GetType().Name}).");
            if (!closingForExit)
            {
                playerStatus.Text = "Аудиоприложения недоступны. Запустите музыку и нажмите «Обновить».";
                playerStatus.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            audioScanInProgress = false;
        }
    }

    private void FillAudioApps(AudioApplication[] available, string? selected)
    {
        audioApps.Items.Clear();
        audioApps.Items.Add(new AudioApplication("", "Авто по плееру"));
        foreach (AudioApplication app in available)
            audioApps.Items.Add(app);

        int index = Array.FindIndex(available, app => string.Equals(app.Path, selected, StringComparison.OrdinalIgnoreCase));
        if (selected is not null && index < 0)
            audioApps.SelectedIndex = audioApps.Items.Add(new AudioApplication(selected, $"{System.IO.Path.GetFileName(selected)} (недоступно)"));
        else
            audioApps.SelectedIndex = index + 1;
    }

    private void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (!TryReadNumber(trigger.Text, 1, 10_000, out int triggerDelay))
        {
            saveStatus.Text = "Введите задержку паузы от 1 до 10 000 мс.";
            tabs.SelectedItem = automationTab;
            trigger.Focus();
            return;
        }

        string? hotkeyProblem;
        try
        {
            ObsEndpoint endpoint = ReadEndpoint();
            _ = endpoint.Address();
            AppSettings previous = currentSettings();
            hotkeyProblem = saveSettings(previous with
            {
                Host = endpoint.Host,
                Port = endpoint.Port,
                UseTls = endpoint.UseTls,
                Password = endpoint.Password,
                ProtectedPassword = passwordEdited ? null : previous.ProtectedPassword,
                Inputs = SelectedInputs,
                SceneFilter = SelectedSceneFilter,
                Scenes = SelectedScenes,
                PlayerId = SelectedPlayer,
                PlaybackMode = SelectedMode,
                DuckingPercent = (int)duckVolume.Value,
                DuckingProcessPath = SelectedAudioPath,
                ThresholdDb = (int)threshold.Value,
                TriggerDelayMs = triggerDelay,
                ResumeDelaySec = (int)resume.Value,
                ToggleHotkey = SelectedHotkey
            });
            passwordEdited = false;
        }
        catch (ObsException error)
        {
            tabs.SelectedItem = connectionTab;
            saveStatus.Text = error.Message;
            return;
        }
        catch (Exception error) when (AppFiles.IsStorageError(error))
        {
            saveStatus.Text = "Не удалось сохранить config.json. Проверьте доступ к папке с логами.";
            AppFiles.Log($"Не удалось сохранить config.json ({error.GetType().Name}).");
            return;
        }

        try
        {
            AppFiles.SetStartup(startup.IsChecked == true);
            saveStatus.Text = hotkeyProblem ?? "Настройки сохранены.";
        }
        catch (Exception error) when (AppFiles.IsStorageError(error))
        {
            saveStatus.Text = "Настройки сохранены. Windows не применила настройку автозапуска.";
            AppFiles.Log($"Не удалось изменить настройку автозапуска ({error.GetType().Name}).");
        }
    }

    private static bool TryReadNumber(string text, int min, int max, out int value) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    private void EndpointChanged()
    {
        StopPreview();
        SetConnectionStatus(ConnectionState.Idle, "Параметры OBS изменены. Нажмите «Проверить подключение».");
    }

    private void RefreshObs(object sender, RoutedEventArgs e) => StartPreview();

    private void StartPreview()
    {
        StopPreview();
        ObsEndpoint endpoint;
        try
        {
            endpoint = ReadEndpoint();
            _ = endpoint.Address();
        }
        catch (ObsException error)
        {
            SetConnectionStatus(ConnectionState.Offline, error.Message);
            return;
        }

        var connection = new CancellationTokenSource();
        previewConnection = connection;
        _ = PreviewAsync(endpoint, connection);
    }

    private void StopPreview()
    {
        CancellationTokenSource? connection = previewConnection;
        previewConnection = null;
        connection?.Cancel();
        UpdateMeter(null);
    }

    private async Task PreviewAsync(ObsEndpoint endpoint, CancellationTokenSource connection)
    {
        using (connection)
        {
            CancellationToken token = connection.Token;
            SetConnectionStatus(ConnectionState.Connecting);
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var obs = new ObsConnection();
                        await obs.ConnectAsync(endpoint, token);
                        ObsInput[] available = await obs.GetInputsAsync(token);
                        ObsScenes sceneList = await obs.GetScenesAsync(token);
                        token.ThrowIfCancellationRequested();
                        FillInputs(available, SelectedInputs);
                        UpdateSceneList(sceneList);
                        UpdateProgramScene(sceneList.Current);
                        SetConnectionStatus(ConnectionState.Connected,
                            available.Length == 0 ? "Добавьте источник в OBS и нажмите «Обновить»." : null);
                        await obs.ListenAsync(OnMeters, token, UpdateProgramScene, UpdateSceneList);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        SetConnectionStatus(ConnectionState.Offline, $"{ObsConnection.Describe(error)} {ObsHelp}");
                        UpdateMeter(null);
                        UpdateProgramScene(null);
                    }
                    await Task.Delay(RetryDelay, token);
                }
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
            }
            finally
            {
                if (ReferenceEquals(previewConnection, connection))
                    previewConnection = null;
            }
        }
    }

    private void SetConnectionStatus(ConnectionState state, string? details = null)
    {
        (string text, string background, string foreground) = state switch
        {
            ConnectionState.Connecting => ("Подключение…", "WaitingBackground", "MutedText"),
            ConnectionState.Connected => ("Подключено", "ReadyBackground", "ReadyText"),
            ConnectionState.Offline => ("Нет подключения", "OfflineBackground", "OfflineText"),
            _ => ("Не подключено", "WaitingBackground", "MutedText")
        };
        connectionBadgeText.Text = text;
        connectionBadge.Background = (WpfBrush)FindResource(background);
        connectionBadgeText.Foreground = (WpfBrush)FindResource(foreground);
        connectionStatus.Text = details ?? "";
        connectionNotice.Visibility = details is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnMeters(JsonElement inputs) => UpdateMeter(ObsConnection.FindPeakDb(inputs, SelectedInputs));

    private void UpdateMeter(double? level)
    {
        lastMeterUpdate = level.HasValue ? Stopwatch.GetTimestamp() : null;
        lastLevel = level;
        meterText.Text = level.HasValue ? $"{level.Value:0} dB" : "Нет сигнала";
        DrawMeter();
    }

    private static double MeterPosition(double db) => Math.Clamp((db + 70) / 70, 0, 1);

    private void DrawMeter()
    {
        meter.Value = lastLevel is { } level ? MeterPosition(level) * 100 : 0;
        meter.Foreground = (WpfBrush)FindResource(lastLevel > threshold.Value ? "MeterAboveThreshold" : "MeterNormal");
        WpfCanvas.SetLeft(thresholdMark, Math.Max(0, (meterFrame.ActualWidth - thresholdMark.Width) * MeterPosition(threshold.Value)));
    }

    private void FillInputs(ObsInput[] available, ObsInput[] selected)
    {
        FillChoices(inputs, available, selected);
        noInputs.Visibility = inputs.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSceneList(ObsScenes snapshot) => FillChoices(scenes, snapshot.Available, SelectedScenes);

    private void UpdateProgramScene(ObsInput? scene)
    {
        programSceneText.Text = $"Текущая сцена: {scene?.Name ?? "—"}";
        programSceneText.ToolTip = programSceneText.Text;
    }

    private static void FillChoices(WpfListBox list, ObsInput[] available, ObsInput[] selected)
    {
        list.Items.Clear();
        foreach (ObsInput input in available)
        {
            var choice = new InputChoice(input, input.Name);
            list.Items.Add(choice);
            if (selected.Any(source => source.Matches(input.Name, input.Uuid)))
                list.SelectedItems.Add(choice);
        }

        foreach (ObsInput input in selected.Where(source => !available.Any(input => source.Matches(input.Name, input.Uuid))))
        {
            var choice = new InputChoice(input, $"{input.Name} (недоступен)");
            list.Items.Add(choice);
            list.SelectedItems.Add(choice);
        }
    }

    private void FillPlayers(string[] ids, string? selected)
    {
        players.Items.Clear();
        players.Items.Add(new PlayerChoice(null, "Авто (Яндекс Музыка)"));
        foreach (string id in ids)
            players.Items.Add(new PlayerChoice(id, id));

        int index = Array.FindIndex(ids, id => string.Equals(id, selected, StringComparison.OrdinalIgnoreCase));
        if (selected is not null && index < 0)
            players.SelectedIndex = players.Items.Add(new PlayerChoice(selected, PlayerSelection.IsBrowser(selected)
                ? $"{selected} (браузер)" : $"{selected} (недоступен)"));
        else
            players.SelectedIndex = index + 1;
    }

    private void UpdateSliderLabels()
    {
        thresholdValue.Text = $"{threshold.Value:0} dB";
        resumeValue.Text = $"{resume.Value:0} сек";
        duckVolumeText.Text = $"{duckVolume.Value:0}% громкости";
        DrawMeter();
    }

    private enum ConnectionState { Idle, Connecting, Connected, Offline }
    private sealed record InputChoice(ObsInput Input, string Text) { public override string ToString() => Text; }
    private sealed record PlayerChoice(string? Id, string Text) { public override string ToString() => Text; }
    private sealed record Option<T>(T Value, string Text) { public override string ToString() => Text; }

    private sealed record HotkeyChoice(int FunctionKey)
    {
        public override string ToString() => FunctionKey == 0 ? "Без сочетания" : $"Ctrl+Alt+F{FunctionKey}";
    }
}
