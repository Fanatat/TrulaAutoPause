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

internal sealed class ObsConnection : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);
    private const int MeterSubscription = 1 << 16;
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
            ["eventSubscriptions"] = MeterSubscription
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
        using var deadline = Deadline(cancellationToken);
        CancellationToken token = deadline.Token;
        const string requestId = "input-list";
        await SendAsync(new { op = 6, d = new { requestType = "GetInputList", requestId } }, token);

        while (true)
        {
            using JsonDocument message = await ReceiveAsync(token);
            JsonElement root = message.RootElement;
            if (root.GetProperty("op").GetInt32() != 7)
                continue;

            JsonElement data = root.GetProperty("d");
            if (data.GetProperty("requestId").GetString() != requestId)
                continue;
            if (!data.GetProperty("requestStatus").GetProperty("result").GetBoolean())
                throw new ObsException("OBS не вернул список источников. Нажмите «Обновить».");

            return data.GetProperty("responseData").GetProperty("inputs").EnumerateArray()
                .Select(input => new ObsInput(
                    input.GetProperty("inputName").GetString() ?? "",
                    OptionalString(input, "inputUuid")))
                .Where(input => input.Name.Length != 0)
                .OrderBy(input => input.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
    }

    public async Task ListenAsync(Action<JsonElement> onMeters, CancellationToken cancellationToken)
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
            if (data.GetProperty("eventType").GetString() == "InputVolumeMeters")
                onMeters(data.GetProperty("eventData").GetProperty("inputs"));
        }
    }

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
