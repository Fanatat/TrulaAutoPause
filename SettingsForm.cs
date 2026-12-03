using System.Diagnostics;
using System.Text.Json;

namespace TrulaAutoPause;

internal sealed class SettingsForm : Form
{
    private const string ObsHelp = "Откройте OBS → Инструменты → Настройки сервера WebSocket → включите сервер.";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(4);
    private readonly Func<AppSettings> currentSettings;
    private readonly Action<AppSettings> saveSettings;
    private readonly TextBox host = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown port = new() { Dock = DockStyle.Fill, Minimum = 1, Maximum = 65535 };
    private readonly TextBox password = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly ComboBox inputs = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox players = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ProgressBar meter = new() { Dock = DockStyle.Fill, Maximum = 100, Height = 20 };
    private readonly Label meterText = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label connectionStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label saveStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly TrackBar threshold = new() { Dock = DockStyle.Fill, Minimum = -60, Maximum = -10, TickFrequency = 5, AutoSize = false, Height = 34 };
    private readonly TrackBar resume = new() { Dock = DockStyle.Fill, Minimum = 1, Maximum = 15, TickFrequency = 1, AutoSize = false, Height = 34 };
    private readonly Label thresholdValue = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly Label resumeValue = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly CheckBox startup = new() { AutoSize = true, Text = "Запускать вместе с Windows" };
    private CancellationTokenSource? previewConnection;
    private long? lastMeterUpdate;
    private string[] playerIds = [];
    private bool closingForExit;

    public SettingsForm(Func<AppSettings> currentSettings, Action<AppSettings> saveSettings)
    {
        this.currentSettings = currentSettings;
        this.saveSettings = saveSettings;
        Text = "TrulaAutoPause — Настройки";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(635, 535);
        MinimumSize = new Size(570, 570);
        MaximizeBox = false;

        var test = new Button { AutoSize = true, Text = "Проверить подключение" };
        var refresh = new Button { AutoSize = true, Text = "Обновить" };
        var save = new Button { AutoSize = true, Text = "Сохранить" };
        var close = new Button { AutoSize = true, Text = "Закрыть" };
        test.Click += (_, _) => StartPreview();
        refresh.Click += (_, _) => StartPreview();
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
        AddRow(obsRows, 30, FieldLabel("Порт"), port);
        AddRow(obsRows, 30, FieldLabel("Пароль"), password);
        AddRow(obsRows, 32, null, test);
        AddRow(obsRows, 54, connectionStatus);
        obsRows.SetColumnSpan(connectionStatus, 3);
        AddRow(obsRows, 32, FieldLabel("Источник OBS"), inputs, refresh);
        AddRow(obsRows, 28, FieldLabel("Уровень звука"), meter, meterText);
        AddRow(layout, 260, Group("OBS Studio", obsRows));

        var musicRows = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        musicRows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        musicRows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        musicRows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 65));
        AddRow(musicRows, 32, FieldLabel("Плеер"), players);
        musicRows.SetColumnSpan(players, 2);
        AddRow(musicRows, 38, FieldLabel("Порог тишины"), threshold, thresholdValue);
        AddRow(musicRows, 38, FieldLabel("Задержка возврата"), resume, resumeValue);
        AddRow(layout, 140, Group("Автопауза", musicRows));
        AddRow(layout, 28, startup);
        AddRow(layout, 32, saveStatus);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(close);
        buttons.Controls.Add(save);
        AddRow(layout, 36, buttons);
        Controls.Add(layout);

        AppSettings settings = currentSettings();
        host.Text = settings.Host;
        port.Value = settings.Port;
        password.Text = settings.Password;
        threshold.Value = settings.ThresholdDb;
        resume.Value = settings.ResumeDelaySec;
        UpdateSliderLabels();
        FillInputs([], settings.Input);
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
        password.TextChanged += (_, _) => EndpointChanged();
        inputs.SelectedIndexChanged += (_, _) => UpdateMeter(null);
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

        string[] ids = sessions.Select(session => session.Id)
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

    private ObsEndpoint ReadEndpoint() => new(host.Text.Trim(), (int)port.Value, password.Text);
    private ObsInput? SelectedInput => (inputs.SelectedItem as InputChoice)?.Input;

    private void Save()
    {
        try
        {
            ObsEndpoint endpoint = ReadEndpoint();
            _ = endpoint.Address();
            saveSettings(currentSettings() with
            {
                Host = endpoint.Host,
                Port = endpoint.Port,
                Password = endpoint.Password,
                Input = SelectedInput,
                PlayerId = (players.SelectedItem as PlayerChoice)?.Id,
                ThresholdDb = threshold.Value,
                ResumeDelaySec = resume.Value
            });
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
            saveStatus.Text = "Настройки сохранены. Можно закрыть окно.";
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
        connectionStatus.Text = "Адрес изменён. Нажмите «Проверить подключение».";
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
                        FillInputs(available, SelectedInput);
                        connectionStatus.Text = available.Length == 0 ? "OBS подключён. Добавьте источник в OBS."
                            : "Подключено к OBS. Выберите источник и проверьте уровень звука.";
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

    private void OnMeters(JsonElement inputs) => UpdateMeter(ObsConnection.FindPeakDb(inputs, SelectedInput));

    private void UpdateMeter(double? level)
    {
        lastMeterUpdate = level.HasValue ? Stopwatch.GetTimestamp() : null;
        meter.Value = level.HasValue ? (int)Math.Clamp(Math.Round(level.Value + 100), 0, 100) : 0;
        meterText.Text = level.HasValue ? $"{level.Value:0} dB" : "Нет сигнала";
    }

    private void FillInputs(ObsInput[] available, ObsInput? selected)
    {
        inputs.BeginUpdate();
        inputs.Items.Clear();
        inputs.Items.Add(new InputChoice(null, "Выберите источник"));
        foreach (ObsInput input in available)
            inputs.Items.Add(new InputChoice(input, input.Name));

        var match = available.FirstOrDefault(input => selected?.Matches(input.Name, input.Uuid) == true);
        if (selected is not null && match is null)
            inputs.SelectedIndex = inputs.Items.Add(new InputChoice(selected, $"{selected.Name} (недоступен)"));
        else
            inputs.SelectedIndex = match is null ? 0 : Array.IndexOf(available, match) + 1;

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
            players.SelectedIndex = players.Items.Add(new PlayerChoice(selected, $"{selected} (недоступен)"));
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

    private sealed record InputChoice(ObsInput? Input, string Text) { public override string ToString() => Text; }
    private sealed record PlayerChoice(string? Id, string Text) { public override string ToString() => Text; }
}
