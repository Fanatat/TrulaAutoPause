using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TrulaAutoPause;

CheckMeterTiming();
await CheckOwnershipAsync();
await CheckWebSocketAsync(authenticated: true, rejectPassword: false);
await CheckWebSocketAsync(authenticated: false, rejectPassword: false);
await CheckWebSocketAsync(authenticated: true, rejectPassword: true);
Console.WriteLine("OK: порог и задержки, ручная пауза, смена медиасессии, OBS WebSocket v5 с паролем и без.");

static void CheckMeterTiming()
{
    var settings = new AppSettings();
    var gate = new AudioGate();
    void Meter(double level, int time) => gate.Observe(level, settings.ThresholdDb, Ms(time));
    AudioState State(int time) => gate.State(Ms(time), settings);

    Meter(-30, 0);
    Require(State(700) == AudioState.Waiting, "a single sample triggered a pause");
    Meter(-45, 50);
    for (int time = 100; time <= 800; time += 50)
        Meter(-30, time);
    Require(State(800) == AudioState.Loud, "700 ms of sound did not trigger a pause");

    Meter(-60, 850);
    Meter(-30, 900);
    for (int time = 950; time <= 4950; time += 50)
        Meter(-60, time);
    Require(State(4949) == AudioState.Waiting && State(4950) == AudioState.Quiet, "silence window was not reset");

    gate.Reset(Ms(0));
    for (int time = 0; time <= 700; time += 50)
        Meter(-30, time);
    gate.Disconnect(Ms(1000));
    gate.Disconnect(Ms(4000));
    Require(State(4999) == AudioState.Waiting && State(5000) == AudioState.Quiet, "repeated disconnect stranded playback");
    Meter(-30, 5250);
    Require(State(5250) == AudioState.Waiting, "reconnect reused a previous sound window");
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

static async Task CheckWebSocketAsync(bool authenticated, bool rejectPassword)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var portProbe = new TcpListener(IPAddress.Loopback, 0);
    portProbe.Start();
    int port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
    portProbe.Stop();

    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    await Task.WhenAll(RunServerAsync(), RunClientAsync()).WaitAsync(timeout.Token);

    async Task RunServerAsync()
    {
        CancellationToken token = timeout.Token;
        HttpListenerContext context = await listener.GetContextAsync().WaitAsync(token);
        using WebSocket socket = (await context.AcceptWebSocketAsync("obswebsocket.json")).WebSocket;
        const string hello = "{\"op\":0,\"d\":{\"rpcVersion\":1";
        await Send(socket, hello, token, end: false);
        await Send(socket, authenticated ? " ,\"authentication\":{\"salt\":\" salt\",\"challenge\":\"challenge\"}}}" : "}}", token);
        using JsonDocument identify = await Read(socket, token);
        JsonElement identifyData = identify.RootElement.GetProperty("d");
        Require(identify.RootElement.GetProperty("op").GetInt32() == 1, "missing Identify");
        Require(identifyData.GetProperty("rpcVersion").GetInt32() == 1, "incorrect RPC version");
        Require(identifyData.GetProperty("eventSubscriptions").GetInt32() == 65536, "incorrect event subscription");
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
        await Send(socket, meter, token);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "OBS shutdown", token);
    }

    async Task RunClientAsync()
    {
        CancellationToken token = timeout.Token;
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
        int frames = 0;
        try
        {
            await obs.ListenAsync(frame =>
            {
                frames++;
                Require(ObsConnection.FindPeakDb(frame, inputs[0]) is double value && Math.Abs(value - -20) < 0.0001,
                    "wrong channel peak or UUID matching");
                Require(ObsConnection.FindPeakDb(frame, new ObsInput("Микрофон", null)) == 0, "legacy name matching failed");
            }, token);
            throw new InvalidOperationException("OBS close was ignored");
        }
        catch (ObsException error) when (error.Message.Contains("закрыл соединение"))
        {
            Require(frames == 1, "a meter frame was lost or replayed");
        }
    }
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
