using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using TrulaAutoPause;

CheckMeterTiming();
CheckSettingsAndMeters();
#if WINDOWS
CheckProtectedConfig();
CheckProblemHistory();
CheckWindowsAudio();
#endif
await CheckMediaPollingAsync();
await CheckMeterOutageAsync(disconnect: true);
await CheckMeterOutageAsync(disconnect: false);
await CheckOwnershipAsync();
await CheckSceneAndDuckingAsync();
await CheckPlayerTestAsync();
await CheckWebSocketAsync(authenticated: true, rejectPassword: false);
await CheckWebSocketAsync(authenticated: false, rejectPassword: false, idleScene: true);
await CheckWebSocketAsync(authenticated: true, rejectPassword: true);
Console.WriteLine("OK: фильтры сцен, приглушение и восстановление громкости, ручная пауза, протокол OBS.");

static void CheckSettingsAndMeters()
{
    const string legacy = """{"Host":"obs-pc","Input":{"Name":"Trula","Uuid":"trula"},"TriggerDelayMs":850}""";
    var settings = JsonSerializer.Deserialize<AppSettings>(legacy)!.Normalize();
    Require(settings.Inputs is [{ Name: "Trula", Uuid: "trula" }] && settings.LegacyInput is null &&
        settings.TriggerDelayMs == 850, "legacy settings did not preserve the selected source and trigger delay");

    Require(settings.Endpoint.Address().Scheme == "ws", "legacy endpoint changed protocol");
    Require((settings with { UseTls = true }).Endpoint.Address().Scheme == "wss", "TLS endpoint did not use wss");

    using var meters = JsonDocument.Parse("""
        [
          {"inputName":"Trula renamed","inputUuid":"trula","inputLevelsMul":[[0,0.03,0.99]]},
          {"inputName":"Alerts","inputLevelsMul":[[0,0,0],[0,0.1,0.99]]},
          {"inputName":"Desktop Audio","inputLevelsMul":[[1,1,1]]}
        ]
        """);
    ObsInput[] selected = [settings.Inputs[0], new ObsInput("Alerts", null)];
    Require(ObsConnection.FindPeakDb(meters.RootElement, selected) is double peak && Math.Abs(peak + 20) < 0.0001,
        "combined meter did not pick the loudest selected post-fader peak");
    Require(ObsConnection.FindPeakDb(meters.RootElement, [new ObsInput("Absent", null)]) is null,
        "an unselected input supplied the meter");

    var listed = settings with { SceneFilter = SceneFilter.AllowList, Scenes = [new ObsInput("Game", "one")] };
    Require(listed.AllowsScene(new ObsInput("Game renamed", "one")) && !listed.AllowsScene(new ObsInput("Game", "other")),
        "scene allow list did not track UUIDs");
    var blocked = listed with { SceneFilter = SceneFilter.BlockList };
    Require(!blocked.AllowsScene(new ObsInput("Game", null)) && blocked.AllowsScene(new ObsInput("Break", null)) &&
        !blocked.AllowsScene(null), "scene block list failed for legacy or unknown scenes");
}

#if WINDOWS
static void CheckWindowsAudio()
{
    AudioApplication[] applications = WindowsAudio.FindActiveApplications();
    Require(applications.All(app => Path.IsPathFullyQualified(app.Path)), "Core Audio returned a non-absolute executable path");
    Console.WriteLine($"OK: native Core Audio enumeration, {applications.Length} active applications.");
}

static void CheckProtectedConfig()
{
    DirectoryInfo folder = Directory.CreateTempSubdirectory("trula-checks-");
    string path = Path.Combine(folder.FullName, "config.json");
    const string password = "OBS secret тест";
    try
    {
        File.WriteAllText(path, JsonSerializer.Serialize(new AppSettings
        {
            LegacyPassword = password, LegacyInput = new ObsInput("Trula", "original")
        }));
        AppSettings migrated = AppFiles.Load(path);
        Require(migrated.Password == password && migrated.Inputs is [{ Uuid: "original" }], "legacy configuration was lost");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        Require(!document.RootElement.TryGetProperty("Password", out _) &&
            !document.RootElement.TryGetProperty("Input", out _) &&
            document.RootElement.TryGetProperty("ProtectedPassword", out _), "migration kept obsolete plaintext fields");
        var saved = AppFiles.Load(path);
        Require(saved.Password == password, "Windows could not decrypt the migrated password");

        AppFiles.Save(path, saved with { Password = "", ProtectedPassword = null });
        Require(AppFiles.Load(path).Password == "", "clearing the password restored the old value");
        Console.WriteLine("OK: миграция и защита пароля OBS через Windows DPAPI.");
    }
    finally
    {
        folder.Delete(recursive: true);
    }
}

static void CheckProblemHistory()
{
    DirectoryInfo folder = Directory.CreateTempSubdirectory("trula-problems-");
    string path = Path.Combine(folder.FullName, "app.log");
    try
    {
        Require(AppFiles.ReadRecentProblems(path).Length == 0, "missing log did not show an empty history");
        const string time = "2026-12-04 12:00:00 +03:00";
        File.WriteAllLines(path, Enumerable.Range(1, 21).Select(index => $"{time}  Сбой: Сообщение {index}"));
        File.AppendAllLines(path, [$"{time}  Подключено к OBS."]);

        ProblemNotice[] recent = AppFiles.ReadRecentProblems(path);
        Require(recent.Length == 20 && recent[0] == new ProblemNotice(time, "Сообщение 21") &&
            recent[^1].Message == "Сообщение 2", "problem history did not retain the 20 most recent failures in order");
        Console.WriteLine("OK: сохранённая история сбоев.");
    }
    finally
    {
        folder.Delete(recursive: true);
    }
}
#endif

static void CheckMeterTiming()
{
    var settings = new AppSettings();
    var gate = new AudioGate();
    void Meter(double level, int time) => gate.Observe(level, settings.ThresholdDb, Ms(time));
    AudioState State(int time) => gate.State(Ms(time), settings);

    Meter(-30, 0);
    Require(State(100) == AudioState.Waiting && State(700) == AudioState.Waiting, "a single sample triggered a pause");
    Meter(-30, 700);
    Require(State(700) == AudioState.Waiting, "a gap in meter data counted as continuous sound");
    Meter(-45, 750);
    for (int time = 800; time < 1500; time += 50)
        Meter(-30, time);
    Require(State(1499) == AudioState.Waiting, "trigger fired before 700 ms of continuous sound");
    AudioReading progress = gate.Read(Ms(1499), settings);
    Require(progress.Above == true && progress.Observed == Ms(650), "the status does not report observed trigger progress");
    Meter(-30, 1500);
    Require(State(1500) == AudioState.Loud, "700 ms of sound did not trigger a pause");
    Require(gate.State(Ms(1500), settings with { TriggerDelayMs = 900 }) == AudioState.Waiting, "configured trigger delay was ignored");

    Meter(-60, 1550);
    Meter(-30, 1600);
    for (int time = 1650; time < 5650; time += 50)
        Meter(-60, time);
    Require(State(5649) == AudioState.Waiting, "music resumed early after an interrupted silence");
    Meter(-60, 5650);
    Require(State(5650) == AudioState.Quiet, "music did not resume after 4 seconds of observed silence");
}

static async Task CheckMediaPollingAsync()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    int attempts = 0;
    var log = new List<string>();
    await MediaPolling.RunAsync(_ =>
    {
        switch (++attempts)
        {
            case 1: throw new COMException();
            case 2: return Task.FromException(new TimeoutException());
            case 3: return Task.FromException(new OperationCanceledException());
            default:
                timeout.Cancel();
                return Task.CompletedTask;
        }
    }, Ms(5), log.Add, timeout.Token);

    Require(attempts == 4 && log.Count == 3, "the media refresh loop stopped after an error");
    Require(log[0].Contains("COMException") && log[1].Contains("TimeoutException") &&
        log[2].Contains("OperationCanceledException"), "media refresh errors were not logged");
}

static async Task CheckMeterOutageAsync(bool disconnect)
{
    var settings = new AppSettings { ResumeDelaySec = 15 };
    var gate = new AudioGate();
    var automation = new MusicAutomation(_ => { });
    var owned = new FakeSession("Yandex.Music", Playback.Playing);
    var manuallyPaused = new FakeSession("Spotify.Music", Playback.Paused);
    IMediaSession[] sessions = [owned, manuallyPaused];
    for (int time = 0; time <= 700; time += 50)
        gate.Observe(-30, settings.ThresholdDb, Ms(time));
    await Tick(700);
    Require(owned.State == Playback.Paused, "outage test started without an owned pause");

    if (disconnect)
    {
        gate.Disconnect(Ms(800));
        gate.Disconnect(Ms(4800));
    }

    int returnAt = disconnect ? 6800 : 6950;
    await Tick(returnAt - 1);
    Require(owned.Plays == 0, "playback resumed during the grace period");
    await Tick(returnAt);
    Require(owned.State == Playback.Playing, "the OBS outage stranded an owned pause");
    Require(manuallyPaused.Plays == 0, "the OBS outage overrode a manual pause");

    gate.Observe(-30, settings.ThresholdDb, Ms(returnAt + 50));
    await Tick(returnAt + 50);
    Require(owned.Pauses == 1, "reconnect reused a previous sound window");

    Task Tick(int time) => automation.TickAsync(settings, gate.State(Ms(time), settings), sessions, Ms(time));
}

static async Task CheckOwnershipAsync()
{
    var settings = new AppSettings();
    var automation = new MusicAutomation(_ => { });
    var player = new FakeSession("Yandex.MUSIC", Playback.Paused);
    IMediaSession[] sessions = [player];

    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(1000));
    await automation.TickAsync(settings, AudioState.Quiet, sessions, Ms(5000));
    Require(player.Pauses == 0 && player.Plays == 0, "manual pause was overridden");

    player.State = Playback.Playing;
    player.AcceptPause = false;
    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(6000));
    await automation.TickAsync(settings, AudioState.Quiet, sessions, Ms(10000));
    Require(player.Pauses == 1 && player.Plays == 0, "an unconfirmed pause was treated as owned");

    player.AcceptPause = true;
    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(11000));
    await automation.TickAsync(settings, AudioState.Waiting, sessions, Ms(12000));
    Require(player.State == Playback.Paused && player.Plays == 0, "player resumed before silence qualified");
    player.AcceptPlay = false;
    await automation.TickAsync(settings, AudioState.Quiet, sessions, Ms(16000));
    await automation.TickAsync(settings, AudioState.Quiet, sessions, Ms(16100));
    Require(player.Plays == 1, "failed play was retried too quickly");
    player.AcceptPlay = true;
    await automation.TickAsync(settings, AudioState.Quiet, sessions, Ms(20000));
    Require(player.State == Playback.Playing && player.Plays == 2, "failed play lost pause ownership");

    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(21000));
    var replacement = new FakeSession(player.Id, Playback.Paused);
    await automation.TickAsync(settings, AudioState.Quiet, [replacement], Ms(25000));
    Require(player.Plays == 2 && replacement.Plays == 0, "a restarted player inherited pause ownership");

    var other = new FakeSession("other-player", Playback.Playing);
    settings = settings with { PlayerId = other.Id };
    await automation.TickAsync(settings, AudioState.Loud, [player, other], Ms(26000));
    await automation.TickAsync(settings with { AutomationEnabled = false }, AudioState.Loud, [player, other], Ms(27000));
    Require(other.Pauses == 1 && other.Plays == 1, "selected player was not released when automation was paused");
}

static async Task CheckPlayerTestAsync()
{
    var settings = new AppSettings();
    var automation = new MusicAutomation(_ => { });
    var player = new FakeSession("Yandex.Music", Playback.Playing);
    var browser = new FakeSession("MSEdge._crx_yandexmusic", Playback.Playing);
    IMediaSession[] sessions = [browser, player];
    Require(PlayerSelection.Find(sessions, null) == player && PlayerSelection.Find(sessions, browser.Id) is null,
        "a browser could be selected by app ID");
    Require(PlayerSelection.Find([player, new FakeSession(player.Id, Playback.Paused)], player.Id) is null,
        "the app ID silently selected between two sessions");

    Task<string> test = automation.TestPlayerAsync(null, sessions, Ms(0));
    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(100));
    Require(player.Pauses == 1 && player.Plays == 0, "automation interfered with the test");
    await test;
    Require(player.State == Playback.Playing && player.Plays == 1 && browser.Pauses == 0, "test did not restore just the tested player");

    player.State = Playback.Paused;
    await automation.TestPlayerAsync(null, sessions, Ms(1000));
    Require(player.Plays == 1 && player.Pauses == 1, "the test resumed a manually paused track");

    player.State = Playback.Playing;
    player.AcceptPlay = false;
    await automation.TestPlayerAsync(null, sessions, Ms(2500));
    player.AcceptPlay = true;
    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(4000));
    Require(player.State == Playback.Playing, "a failed test did not retain the obligation to restore music");

    await automation.TickAsync(settings, AudioState.Quiet, sessions, Ms(5000));
    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(6000));
    player.State = Playback.Playing; // The streamer overrode the automatic pause.
    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(7000));
    int pauses = player.Pauses;
    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(10_500));
    Require(player.Pauses == pauses && player.State == Playback.Playing, "automation overrode the streamer's Play command");
}

static async Task CheckSceneAndDuckingAsync()
{
    var settings = new AppSettings();
    var player = new FakeSession("Yandex.Music", Playback.Playing);
    IMediaSession[] sessions = [player];
    var scene = new MusicAutomation(_ => { });
    await scene.TickAsync(settings, AudioState.Loud, sessions, Ms(0), sceneAllowed: false);
    Require(player.Pauses == 0, "an excluded scene paused music");
    await scene.TickAsync(settings, AudioState.Loud, sessions, Ms(1000));
    Require(scene.Effect == ActiveEffect.Paused, "an allowed scene did not pause playback");
    await scene.TickAsync(settings, AudioState.Loud, sessions, Ms(2000), sceneAllowed: false);
    Require(player.Plays == 1 && scene.Effect == ActiveEffect.None, "a scene change did not release its owned pause");

    player.State = Playback.Paused;
    await scene.TickAsync(settings, AudioState.Loud, sessions, Ms(2500));
    await scene.TickAsync(settings, AudioState.Quiet, sessions, Ms(3000));
    Require(player.Plays == 1, "an originally paused player was resumed");

    settings = settings with { PlaybackMode = PlaybackMode.Duck, DuckingPercent = 25, DuckingProcessPath = "player.exe" };
    var song = new FakeLevel(.8f);
    var secondary = new FakeLevel(.4f);
    int opens = 0;
    var automation = new MusicAutomation(_ => { }, (id, path) =>
    {
        Require(id == player.Id && path == "player.exe", "ducking targeted a different app");
        opens++;
        return new DuckingLease([song, secondary]);
    });

    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(0));
    Require(opens == 0, "ducking acquired a manually paused player");
    player.State = Playback.Playing;
    await automation.TickAsync(settings, AudioState.Quiet, sessions, Ms(1000));
    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(2000));
    Require(automation.Effect == ActiveEffect.Ducked && Math.Abs(song.Volume - .2f) < .001f &&
        Math.Abs(secondary.Volume - .1f) < .001f, "ducking did not scale each original volume");
    Require(song.Writes > 1 && player.Pauses == 1 && player.Plays == 1, "ducking skipped the fade or sent a playback command");

    secondary.Volume = .6f; // The streamer changed the mixer while ducked.
    await automation.TickAsync(settings, AudioState.Loud, sessions, Ms(3000), sceneAllowed: false);
    Require(automation.Effect == ActiveEffect.None && Math.Abs(song.Volume - .8f) < .001f &&
        Math.Abs(secondary.Volume - .6f) < .001f, "scene change restored the wrong volume or overwrote the mixer");
}

static Task CheckWebSocketAsync(bool authenticated, bool rejectPassword, bool idleScene = false)
{
    return WithMockObsAsync(RunServerAsync, RunClientAsync);

    async Task RunServerAsync(WebSocket socket, CancellationToken token)
    {
        const string hello = "{\"op\":0,\"d\":{\"rpcVersion\":1";
        await Send(socket, hello, token, end: false);
        await Send(socket, authenticated ? " ,\"authentication\":{\"salt\":\" salt\",\"challenge\":\"challenge\"}}}" : "}}", token);
        using JsonDocument identify = await Read(socket, token);
        JsonElement identifyData = identify.RootElement.GetProperty("d");
        Require(identify.RootElement.GetProperty("op").GetInt32() == 1, "missing Identify");
        Require(identifyData.GetProperty("rpcVersion").GetInt32() == 1, "incorrect RPC version");
        Require(identifyData.GetProperty("eventSubscriptions").GetInt32() == 65542, "incorrect scene and meter subscriptions");
        Require(identifyData.TryGetProperty("authentication", out JsonElement auth) == authenticated, "incorrect authentication presence");
        if (authenticated && !rejectPassword)
            Require(auth.GetString() == "5V0L/fjnUFGrYDZAcNL5jQ+NsTtpB8ziA6Vjij7WNkI=", "incorrect password hash");

        if (rejectPassword)
        {
            await socket.CloseOutputAsync((WebSocketCloseStatus)4009, "Authentication Failed", token);
            return;
        }

        await Send(socket, """{"op":2,"d":{"negotiatedRpcVersion":1}}""", token);
        using JsonDocument request = await Read(socket, token);
        JsonElement requestData = request.RootElement.GetProperty("d");
        Require(requestData.GetProperty("requestType").GetString() == "GetInputList", "missing GetInputList");
        const string meter = """
            {"op":5,"d":{"eventType":"InputVolumeMeters","eventData":{"inputs":[
              {"inputName":"Новое имя","inputUuid":"trula","inputLevelsMul":[[0.01,0.02,0.9],[0.01,0.1,0.9]]},
              {"inputName":"Микрофон","inputLevelsMul":[[0.5,1.0,1.0]]}
            ]}}}
            """;
        await Send(socket, meter, token);
        await Send(socket, JsonSerializer.Serialize(new
        {
            op = 7,
            d = new
            {
                requestId = requestData.GetProperty("requestId").GetString(),
                requestStatus = new { result = true },
                responseData = new { inputs = new[] { new { inputName = "Trula", inputUuid = "trula" } } }
            }
        }), token);
        using JsonDocument sceneRequest = await Read(socket, token);
        JsonElement sceneData = sceneRequest.RootElement.GetProperty("d");
        Require(sceneData.GetProperty("requestType").GetString() == "GetSceneList", "missing GetSceneList");
        await Send(socket, JsonSerializer.Serialize(new
        {
            op = 7,
            d = new
            {
                requestId = sceneData.GetProperty("requestId").GetString(),
                requestStatus = new { result = true },
                responseData = new { currentProgramSceneName = "Game", currentProgramSceneUuid = "game",
                    scenes = new[] { new { sceneName = "Game", sceneUuid = "game" }, new { sceneName = "Break", sceneUuid = "break" } } }
            }
        }), token);
        if (idleScene)
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        await Send(socket, """{"op":5,"d":{"eventType":"CurrentProgramSceneChanged","eventData":{"sceneName":"Break","sceneUuid":"break"}}}""", token);
        await Send(socket, meter, token);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "OBS shutdown", token);
    }

    async Task RunClientAsync(int port, CancellationToken token)
    {
        using var obs = new ObsConnection();
        try
        {
            await obs.ConnectAsync(new ObsEndpoint("127.0.0.1", port, rejectPassword ? "wrong" : "тест"), token);
            Require(!rejectPassword, "bad password was accepted");
        }
        catch (ObsException error) when (rejectPassword && error.Message.Contains("отклонил пароль"))
        {
            return;
        }

        ObsInput[] inputs = await obs.GetInputsAsync(token);
        Require(inputs is [{ Name: "Trula", Uuid: "trula" }], "GetInputList did not return the source");
        ObsScenes sceneSnapshot = await obs.GetScenesAsync(token);
        Require(sceneSnapshot.Current?.Uuid == "game" && sceneSnapshot.Available.Length == 2, "GetSceneList did not return scenes");
        ObsInput? currentScene = sceneSnapshot.Current;
        int frames = 0;
        try
        {
            await obs.ListenAsync(frame =>
            {
                frames++;
                Require(ObsConnection.FindPeakDb(frame, inputs) is double value && Math.Abs(value - -20) < 0.0001,
                    "wrong channel peak or UUID matching");
                Require(ObsConnection.FindPeakDb(frame, [new ObsInput("Микрофон", null)]) == 0, "legacy name matching failed");
            }, token, onScene: changed => currentScene = changed);
            throw new InvalidOperationException("OBS close was ignored");
        }
        catch (ObsException error) when (error.Message.Contains("закрыл соединение"))
        {
            Require(frames == 1, "a meter frame was lost or replayed");
            Require(currentScene?.Uuid == "break", "current program scene event was not delivered");
        }
    }
}

static async Task WithMockObsAsync(Func<WebSocket, CancellationToken, Task> respond, Func<int, CancellationToken, Task> check)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    CancellationToken token = timeout.Token;
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    builder.Logging.ClearProviders();
    await using var mock = builder.Build();
    var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    mock.UseWebSockets();
    mock.Run(async context =>
    {
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync("obswebsocket.json");
            await respond(socket, token);
            completed.SetResult();
        }
        catch (Exception error)
        {
            completed.SetException(error);
        }
    });

    await mock.StartAsync(token);
    int port = new Uri(mock.Urls.Single()).Port;
    await Task.WhenAll(completed.Task, check(port, token)).WaitAsync(token);
}

static Task Send(WebSocket socket, string text, CancellationToken token, bool end = true) =>
    socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, end, token);

static async Task<JsonDocument> Read(WebSocket socket, CancellationToken token)
{
    byte[] buffer = new byte[4096];
    using var message = new MemoryStream();
    ValueWebSocketReceiveResult result;
    do
    {
        result = await socket.ReceiveAsync(buffer.AsMemory(), token);
        Require(result.MessageType == WebSocketMessageType.Text, "mock OBS expected JSON");
        message.Write(buffer, 0, result.Count);
    } while (!result.EndOfMessage);
    return JsonDocument.Parse(message.ToArray());
}

static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);
static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class FakeSession(string id, Playback state) : IMediaSession
{
    public string Id { get; } = id;
    public Playback State { get; set; } = state;
    public int Pauses { get; private set; }
    public int Plays { get; private set; }
    public bool AcceptPause { get; set; } = true;
    public bool AcceptPlay { get; set; } = true;

    public Task<bool> TryPauseAsync()
    {
        Pauses++;
        if (AcceptPause)
            State = Playback.Paused;
        return Task.FromResult(AcceptPause);
    }

    public Task<bool> TryPlayAsync()
    {
        Plays++;
        if (AcceptPlay)
            State = Playback.Playing;
        return Task.FromResult(AcceptPlay);
    }
}

sealed class FakeLevel(float initial) : IAudioLevel
{
    private float volume = initial;
    public int Writes { get; private set; }
    public float Volume
    {
        get => volume;
        set
        {
            Writes++;
            volume = value;
        }
    }

    public void Dispose() { }
}
