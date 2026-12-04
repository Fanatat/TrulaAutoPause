using System.Text.Json.Serialization;

namespace TrulaAutoPause;

internal sealed record ObsEndpoint(string Host, int Port, string Password, bool UseTls = false)
{
    public Uri Address()
    {
        string host = Host.Trim();
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || Port is < 1 or > 65535)
            throw new ObsException("Укажите имя или IP-адрес OBS без схемы и порт от 1 до 65535.");

        return new UriBuilder(UseTls ? "wss" : "ws", host, Port).Uri;
    }
}

internal sealed record ObsInput(string Name, string? Uuid)
{
    public bool Matches(string? name, string? uuid) =>
        !string.IsNullOrEmpty(Uuid) && !string.IsNullOrEmpty(uuid)
            ? string.Equals(Uuid, uuid, StringComparison.OrdinalIgnoreCase)
            : string.Equals(Name, name, StringComparison.Ordinal);
}

internal enum SceneFilter { All, AllowList, BlockList }
internal enum PlaybackMode { Pause, Duck }

internal sealed record AppSettings
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 4455;
    public bool UseTls { get; init; }
    [JsonIgnore]
    public string Password { get; init; } = "";
    [JsonPropertyName("Password"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyPassword { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProtectedPassword { get; init; }
    [JsonPropertyName("Input"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ObsInput? LegacyInput { get; init; }
    public ObsInput[] Inputs { get; init; } = [];
    public SceneFilter SceneFilter { get; init; }
    public ObsInput[] Scenes { get; init; } = [];
    public string? PlayerId { get; init; }
    public PlaybackMode PlaybackMode { get; init; }
    public int DuckingPercent { get; init; } = 25;
    public string? DuckingProcessPath { get; init; }
    public int ThresholdDb { get; init; } = -45;
    public int TriggerDelayMs { get; init; } = 700;
    public int ResumeDelaySec { get; init; } = 4;
    public bool AutomationEnabled { get; init; } = true;
    public int ToggleHotkey { get; init; } = 9;
    public bool NotifyProblems { get; init; }

    [JsonIgnore]
    public ObsEndpoint Endpoint => new(Host, Port, Password, UseTls);

    public bool AllowsScene(ObsInput? scene)
    {
        if (SceneFilter == SceneFilter.All)
            return true;
        if (scene is null)
            return false;
        bool listed = Scenes.Any(entry => entry.Matches(scene.Name, scene.Uuid));
        return SceneFilter == SceneFilter.AllowList ? listed : !listed;
    }

    public AppSettings Normalize() => this with
    {
        Host = string.IsNullOrWhiteSpace(Host) ? "127.0.0.1" : Host.Trim(),
        Port = Math.Clamp(Port, 1, 65535),
        Inputs = (Inputs ?? []).Concat(LegacyInput is { } input ? [input] : [])
            .Where(item => !string.IsNullOrWhiteSpace(item?.Name))
            .Distinct().ToArray(),
        LegacyInput = null,
        Scenes = (Scenes ?? []).Where(item => !string.IsNullOrWhiteSpace(item?.Name)).Distinct().ToArray(),
        SceneFilter = Enum.IsDefined(SceneFilter) ? SceneFilter : SceneFilter.All,
        PlayerId = string.IsNullOrWhiteSpace(PlayerId) ? null : PlayerId,
        PlaybackMode = Enum.IsDefined(PlaybackMode) ? PlaybackMode : PlaybackMode.Pause,
        DuckingPercent = Math.Clamp(DuckingPercent, 0, 100),
        DuckingProcessPath = string.IsNullOrWhiteSpace(DuckingProcessPath) ? null : DuckingProcessPath,
        ThresholdDb = Math.Clamp(ThresholdDb, -60, -10),
        TriggerDelayMs = Math.Clamp(TriggerDelayMs, 1, 10_000),
        ResumeDelaySec = Math.Clamp(ResumeDelaySec, 1, 15),
        ToggleHotkey = ToggleHotkey is 0 or >= 8 and <= 11 ? ToggleHotkey : 9
    };
}
