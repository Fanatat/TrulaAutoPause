using System.Diagnostics;
using System.Text.Json;

namespace TrulaAutoPause;

internal sealed class SettingsForm : Form
{
    private const string ObsHelp = "Откройте OBS → Инструменты → Настройки сервера WebSocket → включите сервер.";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(4);
    private readonly Func<AppSettings> currentSettings;
    private readonly Func<AppSettings, string?> saveSettings;
    private readonly Func<string?, Task<string>> checkPlayer;
    private readonly TextBox host = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown port = new() { Dock = DockStyle.Fill, Minimum = 1, Maximum = 65535 };
    private readonly TextBox password = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly CheckBox tls = new() { AutoSize = true, Text = "TLS (wss://)" };
    private readonly CheckedListBox inputs = new() { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false };
    private readonly ComboBox players = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button testPlayer = new() { AutoSize = true, Text = "Тест плеера" };
    private readonly ProgressBar meter = new() { Dock = DockStyle.Fill, Maximum = 100, Height = 20 };
    private readonly Label meterText = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label connectionStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label playerStatus = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label saveStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly TrackBar threshold = new() { Dock = DockStyle.Fill, Minimum = -60, Maximum = -10, TickFrequency = 5, AutoSize = false, Height = 34 };
    private readonly TrackBar resume = new() { Dock = DockStyle.Fill, Minimum = 1, Maximum = 15, TickFrequency = 1, AutoSize = false, Height = 34 };
    private readonly NumericUpDown trigger = new() { Dock = DockStyle.Fill, Minimum = 1, Maximum = 10_000, Increment = 50 };
    private readonly Label thresholdValue = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label resumeValue = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly CheckBox startup = new() { AutoSize = true, Text = "Запускать вместе с Windows" };
    private readonly CheckBox notifications = new() { AutoSize = true, Text = "Уведомлять о сбоях" };
    private readonly ComboBox hotkeys = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 135 };
    private CancellationTokenSource? previewConnection;
    private long? lastMeterUpdate;
    private string[] playerIds = [];
    private bool passwordEdited;
    private bool closingForExit;

    public SettingsForm(Func<AppSettings> currentSettings, Func<AppSettings, string?> saveSettings,
        Func<string?, Task<string>> checkPlayer)
    {
        this.currentSettings = currentSettings;
        this.saveSettings = saveSettings;
        this.checkPlayer = checkPlayer;
        Text = "TrulaAutoPause — Настройки";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(645, 670);
        MinimumSize = new Size(580, 565);
        MaximizeBox = false;

        var test = new Button { AutoSize = true, Text = "Проверить подключение" };
        var refresh = new Button { AutoSize = true, Text = "Обновить" };
        var save = new Button { AutoSize = true, Text = "Сохранить" };
        var close = new Button { AutoSize = true, Text = "Закрыть" };
        test.Click += (_, _) => StartPreview();
        refresh.Click += (_, _) => StartPreview();
        testPlayer.Click += async (_, _) => await CheckPlayerAsync();
        save.Click += (_, _) => Save();
        close.Click += (_, _) => Hide();
        AcceptButton = save;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, AutoScroll = true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var obsRows = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        obsRows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
        obsRows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        obsRows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 105));
        AddRow(obsRows, 30, FieldLabel("Хост"), host);
        AddRow(obsRows, 30, FieldLabel("Порт"), port, tls);
        AddRow(obsRows, 30, FieldLabel("Пароль"), password);
        AddRow(obsRows, 32, null, test);
        AddRow(obsRows, 54, connectionStatus);
        obsRows.SetColumnSpan(connectionStatus, 3);
        AddRow(obsRows, 88, FieldLabel("Источники OBS"), inputs, refresh);
        AddRow(obsRows, 28, FieldLabel("Макс. уровень"), meter, meterText);
        AddRow(layout, 326, Group("OBS Studio", obsRows));

        var musicRows = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        musicRows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        musicRows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        musicRows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 105));
        AddRow(musicRows, 32, FieldLabel("Плеер"), players, testPlayer);
        AddRow(musicRows, 38, playerStatus);
        musicRows.SetColumnSpan(playerStatus, 3);
        AddRow(musicRows, 38, FieldLabel("Порог тишины"), threshold, thresholdValue);
        AddRow(musicRows, 28, FieldLabel("Задержка паузы"), trigger, FieldLabel("мс"));
        AddRow(musicRows, 38, FieldLabel("Задержка возврата"), resume, resumeValue);
        AddRow(layout, 208, Group("Автопауза", musicRows));
        var shortcuts = new FlowLayoutPanel { Dock = DockStyle.Fill };
        shortcuts.Controls.Add(FieldLabel("Горячая клавиша"));
        shortcuts.Controls.Add(hotkeys);
        shortcuts.Controls.Add(notifications);
        AddRow(layout, 32, shortcuts);
        AddRow(layout, 28, startup);
        var footer = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 68, Padding = new Padding(12, 0, 12, 0), ColumnCount = 1 };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(footer, 32, saveStatus);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(close);
        buttons.Controls.Add(save);
        AddRow(footer, 36, buttons);
        Controls.Add(layout);
        Controls.Add(footer);

        AppSettings settings = currentSettings();
        host.Text = settings.Host;
        port.Value = settings.Port;
        tls.Checked = settings.UseTls;
        password.Text = settings.Password;
        threshold.Value = settings.ThresholdDb;
        resume.Value = settings.ResumeDelaySec;
        trigger.Value = settings.TriggerDelayMs;
        notifications.Checked = settings.NotifyProblems;
        hotkeys.Items.Add(new HotkeyChoice(0));
        for (int functionKey = 8; functionKey <= 11; functionKey++)
            hotkeys.Items.Add(new HotkeyChoice(functionKey));
        hotkeys.SelectedIndex = settings.ToggleHotkey == 0 ? 0 : settings.ToggleHotkey - 7;
        UpdateSliderLabels();
        FillInputs([], settings.Inputs);
        FillPlayers([], settings.PlayerId);
        try
        {
            startup.Checked = AppFiles.StartsWithWindows();
        }
        catch (Exception error) when (AppFiles.IsStorageError(error))
        {
            saveStatus.Text = "Не удалось прочитать настройку автозапуска Windows.";
        }

        host.TextChanged += (_, _) => EndpointChanged();
        port.ValueChanged += (_, _) => EndpointChanged();
        tls.CheckedChanged += (_, _) => EndpointChanged();
        password.TextChanged += (_, _) =>
        {
            passwordEdited = true;
            EndpointChanged();
        };
        inputs.ItemCheck += (_, _) => UpdateMeter(null);
        threshold.ValueChanged += (_, _) => UpdateSliderLabels();
        resume.ValueChanged += (_, _) => UpdateSliderLabels();
        UpdateMeter(null);
        VisibleChanged += (_, _) =>
        {
            if (Visible && !closingForExit)
                StartPreview();
            else
                StopPreview();
        };
    }

    public void UpdateLiveStatus(IReadOnlyList<IMediaSession>? sessions)
    {
        if (lastMeterUpdate is { } updated && Stopwatch.GetElapsedTime(updated) >= TimeSpan.FromMilliseconds(750))
            UpdateMeter(null);

        if (players.DroppedDown || !Visible || sessions is null)
            return;

        string[] ids = sessions.Select(session => session.Id).Where(id => !PlayerSelection.IsBrowser(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.SequenceEqual(playerIds, StringComparer.OrdinalIgnoreCase))
            return;

        playerIds = ids;
        FillPlayers(ids, (players.SelectedItem as PlayerChoice)?.Id);
    }

    public void CloseForExit()
    {
        closingForExit = true;
        StopPreview();
        Hide();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!closingForExit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    private ObsEndpoint ReadEndpoint() => new(host.Text.Trim(), (int)port.Value, password.Text, tls.Checked);
    private ObsInput[] SelectedInputs => inputs.CheckedItems.Cast<InputChoice>().Select(choice => choice.Input).ToArray();
    private string? SelectedPlayer => (players.SelectedItem as PlayerChoice)?.Id;

    private async Task CheckPlayerAsync()
    {
        testPlayer.Enabled = false;
        playerStatus.Text = "Проверка паузы и возврата музыки…";
        try
        {
            playerStatus.Text = await checkPlayer(SelectedPlayer);
        }
        finally
        {
            testPlayer.Enabled = true;
        }
    }

    private void Save()
    {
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
                PlayerId = SelectedPlayer,
                ThresholdDb = threshold.Value,
                TriggerDelayMs = (int)trigger.Value,
                ResumeDelaySec = resume.Value,
                ToggleHotkey = (hotkeys.SelectedItem as HotkeyChoice)?.FunctionKey ?? 0,
                NotifyProblems = notifications.Checked
            });
            passwordEdited = false;
        }
        catch (ObsException error)
        {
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
            AppFiles.SetStartup(startup.Checked);
            saveStatus.Text = hotkeyProblem ?? "Настройки сохранены. Можно закрыть окно.";
        }
        catch (Exception error) when (AppFiles.IsStorageError(error))
        {
            saveStatus.Text = "Настройки сохранены. Windows не применила настройку автозапуска.";
            AppFiles.Log($"Не удалось изменить настройку автозапуска ({error.GetType().Name}).");
        }
    }

    private void EndpointChanged()
    {
        StopPreview();
        connectionStatus.Text = "Параметры OBS изменены. Нажмите «Проверить подключение».";
    }

    private void StartPreview()
    {
        StopPreview();
        var connection = new CancellationTokenSource();
        previewConnection = connection;
        _ = PreviewAsync(ReadEndpoint(), connection);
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
            connectionStatus.Text = "Подключение к OBS…";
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
                        token.ThrowIfCancellationRequested();
                        FillInputs(available, SelectedInputs);
                        connectionStatus.Text = available.Length == 0 ? "OBS подключён. Добавьте источник в OBS."
                            : "Подключено к OBS. Отметьте нужные источники и проверьте уровень звука.";
                        await obs.ListenAsync(OnMeters, token);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        connectionStatus.Text = $"{ObsConnection.Describe(error)}{Environment.NewLine}{ObsHelp}";
                        UpdateMeter(null);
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

    private void OnMeters(JsonElement inputs) => UpdateMeter(ObsConnection.FindPeakDb(inputs, SelectedInputs));

    private void UpdateMeter(double? level)
    {
        lastMeterUpdate = level.HasValue ? Stopwatch.GetTimestamp() : null;
        meter.Value = level.HasValue ? (int)Math.Clamp(Math.Round(level.Value + 100), 0, 100) : 0;
        meterText.Text = level.HasValue ? $"{level.Value:0} dB" : "Нет сигнала";
    }

    private void FillInputs(ObsInput[] available, ObsInput[] selected)
    {
        inputs.BeginUpdate();
        inputs.Items.Clear();
        foreach (ObsInput input in available)
            inputs.Items.Add(new InputChoice(input, input.Name), selected.Any(source => source.Matches(input.Name, input.Uuid)));
        foreach (ObsInput input in selected.Where(source => !available.Any(input => source.Matches(input.Name, input.Uuid))))
            inputs.Items.Add(new InputChoice(input, $"{input.Name} (недоступен)"), isChecked: true);

        inputs.EndUpdate();
    }

    private void FillPlayers(string[] ids, string? selected)
    {
        players.BeginUpdate();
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

        players.EndUpdate();
    }

    private void UpdateSliderLabels()
    {
        thresholdValue.Text = $"{threshold.Value} dB";
        resumeValue.Text = $"{resume.Value} сек";
    }

    private static Label FieldLabel(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };

    private static GroupBox Group(string text, Control child)
    {
        var group = new GroupBox { Text = text, Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 4) };
        group.Controls.Add(child);
        return group;
    }

    private static void AddRow(TableLayoutPanel table, float height, params Control?[] controls)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        for (int column = 0; column < controls.Length; column++)
        {
            if (controls[column] is { } control)
                table.Controls.Add(control, column, row);
        }
    }

    private sealed record InputChoice(ObsInput Input, string Text) { public override string ToString() => Text; }
    private sealed record PlayerChoice(string? Id, string Text) { public override string ToString() => Text; }
    private sealed record HotkeyChoice(int FunctionKey)
    {
        public override string ToString() => FunctionKey == 0 ? "Выключена" : $"Ctrl+Alt+F{FunctionKey}";
    }
}
