using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrulaAutoPause;

internal sealed class ObsException(string message, bool authenticationError = false) : Exception(message)
{
    public bool AuthenticationError { get; } = authenticationError;
}

internal sealed record ObsScenes(ObsInput? Current, ObsInput[] Available);

internal sealed class ObsConnection : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    private const int Subscriptions = (1 << 16) | (1 << 2) | (1 << 1); // Volume meters, scenes, configuration.
    private const int MaxMessageBytes = 2 * 1024 * 1024;

    private readonly ClientWebSocket socket = new();
    private readonly byte[] receiveBuffer = new byte[16 * 1024];
    private readonly ArrayBufferWriter<byte> messageBuffer = new();

    public async Task ConnectAsync(ObsEndpoint endpoint, CancellationToken cancellationToken)
    {
        using var deadline = Deadline(cancellationToken);
        CancellationToken token = deadline.Token;
        socket.Options.AddSubProtocol("obswebsocket.json");
        await socket.ConnectAsync(endpoint.Address(), token);

        using JsonDocument hello = await ReceiveAsync(token);
        JsonElement data = Payload(hello, 0);
        var identify = new Dictionary<string, object>
        {
            ["rpcVersion"] = 1,
            ["eventSubscriptions"] = Subscriptions
        };
        if (data.TryGetProperty("authentication", out JsonElement auth))
        {
            if (endpoint.Password.Length == 0)
                throw new ObsException("OBS требует пароль. Введите его из настроек WebSocket.", authenticationError: true);

            string secret = Hash(endpoint.Password + auth.GetProperty("salt").GetString());
            identify["authentication"] = Hash(secret + auth.GetProperty("challenge").GetString());
        }

        await SendAsync(new { op = 1, d = identify }, token);
        using JsonDocument identified = await ReceiveAsync(token);
        if (Payload(identified, 2).GetProperty("negotiatedRpcVersion").GetInt32() != 1)
            throw new ObsException("Требуется OBS Studio 28 или новее с WebSocket v5.");
    }

    public async Task<ObsInput[]> GetInputsAsync(CancellationToken cancellationToken)
    {
        JsonElement response = await RequestAsync("GetInputList", cancellationToken);
        return ReadItems(response, "inputs", "inputName", "inputUuid");
    }

    public async Task<ObsScenes> GetScenesAsync(CancellationToken cancellationToken)
    {
        ObsInput? lastEvent = null;
        bool observedChange = false;
        JsonElement response = await RequestAsync("GetSceneList", cancellationToken, data =>
        {
            string? type = data.GetProperty("eventType").GetString();
            if (type is not ("CurrentProgramSceneChanged" or "CurrentSceneCollectionChanging"))
                return;
            observedChange = true;
            lastEvent = type == "CurrentProgramSceneChanged"
                ? ReadSource(data.GetProperty("eventData"), "sceneName", "sceneUuid") : null;
        });
        ObsInput? current = observedChange ? lastEvent : ReadSource(response, "currentProgramSceneName", "currentProgramSceneUuid");
        return new ObsScenes(current, ReadItems(response, "scenes", "sceneName", "sceneUuid"));
    }

    private async Task<JsonElement> RequestAsync(string requestType, CancellationToken cancellationToken,
        Action<JsonElement>? onEvent = null)
    {
        using var deadline = Deadline(cancellationToken);
        CancellationToken token = deadline.Token;
        string requestId = Guid.NewGuid().ToString("N");
        await SendAsync(new { op = 6, d = new { requestType, requestId } }, token);

        while (true)
        {
            using JsonDocument message = await ReceiveAsync(token);
            JsonElement root = message.RootElement;
            int opcode = root.GetProperty("op").GetInt32();
            if (opcode == 5)
                onEvent?.Invoke(root.GetProperty("d"));
            if (opcode != 7)
                continue;

            JsonElement data = root.GetProperty("d");
            if (data.GetProperty("requestId").GetString() != requestId)
                continue;
            if (!data.GetProperty("requestStatus").GetProperty("result").GetBoolean())
                throw new ObsException("OBS не вернул список сцен или источников. Нажмите «Обновить».");

            return data.GetProperty("responseData").Clone();
        }
    }

    public async Task ListenAsync(Action<JsonElement> onMeters, CancellationToken cancellationToken,
        Action<ObsInput?>? onScene = null, Action<ObsScenes>? onScenesRefreshed = null)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            // Idle scenes can keep the connection open without sending meter events.
            using JsonDocument message = await ReceiveAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            JsonElement root = message.RootElement;
            if (root.GetProperty("op").GetInt32() != 5)
                continue;

            JsonElement data = root.GetProperty("d");
            switch (data.GetProperty("eventType").GetString())
            {
                case "InputVolumeMeters":
                    onMeters(data.GetProperty("eventData").GetProperty("inputs"));
                    break;
                case "CurrentProgramSceneChanged":
                    onScene?.Invoke(ReadSource(data.GetProperty("eventData"), "sceneName", "sceneUuid"));
                    break;
                case "CurrentSceneCollectionChanging":
                    onScene?.Invoke(null);
                    break;
                case "CurrentSceneCollectionChanged":
                    if (onScene is not null || onScenesRefreshed is not null)
                    {
                        ObsScenes scenes = await GetScenesAsync(cancellationToken);
                        onScene?.Invoke(scenes.Current);
                        onScenesRefreshed?.Invoke(scenes);
                    }
                    break;
            }
        }
    }

    private static ObsInput[] ReadItems(JsonElement response, string array, string name, string uuid) =>
        response.GetProperty(array).EnumerateArray()
            .Select(item => ReadSource(item, name, uuid)).OfType<ObsInput>()
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    private static ObsInput? ReadSource(JsonElement data, string name, string uuid) =>
        OptionalString(data, name) is { Length: > 0 } value ? new ObsInput(value, OptionalString(data, uuid)) : null;

    public static double? FindPeakDb(JsonElement inputs, IReadOnlyList<ObsInput> selected)
    {
        if (selected.Count == 0)
            return null;

        double? peak = null;
        foreach (JsonElement input in inputs.EnumerateArray())
        {
            string? name = OptionalString(input, "inputName");
            string? uuid = OptionalString(input, "inputUuid");
            if (!selected.Any(source => source.Matches(name, uuid)))
                continue;

            peak ??= 0;
            foreach (JsonElement channel in input.GetProperty("inputLevelsMul").EnumerateArray())
            {
                // OBS sends [magnitude, peak, input peak] for each channel.
                if (channel.GetArrayLength() > 1 && channel[1].ValueKind == JsonValueKind.Number &&
                    channel[1].TryGetDouble(out double value) && double.IsFinite(value))
                    peak = Math.Max(peak.Value, value);
            }
        }
        if (peak is not { } amplitude)
            return null;
        return amplitude > 0 ? 20 * Math.Log10(amplitude) : -100;
    }

    public static string Describe(Exception error) => error switch
    {
        ObsException => error.Message,
        OperationCanceledException => "OBS не ответил вовремя. Проверьте адрес и порт.",
        WebSocketException => "Не удалось подключиться к OBS. Проверьте адрес и порт.",
        _ => "OBS прислал неожиданный ответ. Проверьте, что используется WebSocket v5."
    };

    public void Dispose() => socket.Dispose();

    private async Task<JsonDocument> ReceiveAsync(CancellationToken token)
    {
        messageBuffer.Clear();
        while (true)
        {
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(receiveBuffer.AsMemory(), token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if ((int?)socket.CloseStatus == 4009)
                    throw new ObsException("OBS отклонил пароль. Проверьте пароль WebSocket.", authenticationError: true);
                throw new ObsException("OBS закрыл соединение.");
            }
            if (result.MessageType != WebSocketMessageType.Text ||
                messageBuffer.WrittenCount + result.Count > MaxMessageBytes)
                throw new ObsException("OBS прислал неподдерживаемое сообщение.");

            messageBuffer.Write(receiveBuffer.AsSpan(0, result.Count));
            if (result.EndOfMessage)
                return JsonDocument.Parse(messageBuffer.WrittenMemory);
        }
    }

    private Task SendAsync<T>(T message, CancellationToken token) => socket.SendAsync(
        new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message)), WebSocketMessageType.Text, true, token);

    private static JsonElement Payload(JsonDocument message, int opcode)
    {
        JsonElement root = message.RootElement;
        if (root.GetProperty("op").GetInt32() != opcode)
            throw new ObsException("OBS не подтвердил подключение по WebSocket v5.");
        return root.GetProperty("d");
    }

    private static string? OptionalString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) ? value.GetString() : null;

    private static string Hash(string value) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static CancellationTokenSource Deadline(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(Timeout);
        return source;
    }
}
