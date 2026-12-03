using System.Text.Json.Serialization;

namespace TrulaAutoPause;

internal sealed record ObsEndpoint(string Host, int Port, string Password)
{
    public Uri Address()
    {
        string host = Host.Trim();
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || Port is < 1 or > 65535)
            throw new ObsException("Укажите имя или IP-адрес OBS без ws:// и порт от 1 до 65535.");

        return new UriBuilder("ws", host, Port).Uri;
    }
}

internal sealed record ObsInput(string Name, string? Uuid)
{
    public bool Matches(string? name, string? uuid) =>
        !string.IsNullOrEmpty(Uuid) && !string.IsNullOrEmpty(uuid)
            ? string.Equals(Uuid, uuid, StringComparison.OrdinalIgnoreCase)
            : string.Equals(Name, name, StringComparison.Ordinal);
}

internal sealed record AppSettings
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 4455;
    public string Password { get; init; } = "";
    public ObsInput? Input { get; init; }
    public string? PlayerId { get; init; }
    public int ThresholdDb { get; init; } = -45;
    public int TriggerDelayMs { get; init; } = 700;
    public int ResumeDelaySec { get; init; } = 4;
    public bool AutomationEnabled { get; init; } = true;

    [JsonIgnore]
    public ObsEndpoint Endpoint => new(Host, Port, Password);
}
