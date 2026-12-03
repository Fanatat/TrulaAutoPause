using System.Security;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace TrulaAutoPause;

internal static class AppFiles
{
    private const int LogLimitBytes = 2 * 1024 * 1024;
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "TrulaAutoPause";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrulaAutoPause");
    private static string ConfigPath => Path.Combine(DirectoryPath, "config.json");
    private static string StartupCommand => $"\"{Application.ExecutablePath}\" --tray";

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
                return new AppSettings();

            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(ConfigPath)) ?? new AppSettings();
            return settings with
            {
                Host = string.IsNullOrWhiteSpace(settings.Host) ? "127.0.0.1" : settings.Host.Trim(),
                Port = Math.Clamp(settings.Port, 1, 65535),
                Password = settings.Password ?? "",
                Input = string.IsNullOrWhiteSpace(settings.Input?.Name) ? null : settings.Input,
                PlayerId = string.IsNullOrWhiteSpace(settings.PlayerId) ? null : settings.PlayerId,
                ThresholdDb = Math.Clamp(settings.ThresholdDb, -60, -10),
                TriggerDelayMs = Math.Clamp(settings.TriggerDelayMs, 1, 10_000),
                ResumeDelaySec = Math.Clamp(settings.ResumeDelaySec, 1, 15)
            };
        }
        catch (Exception error) when (error is JsonException || IsStorageError(error))
        {
            Log($"Не удалось прочитать config.json ({error.GetType().Name}). Используются настройки по умолчанию.");
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(DirectoryPath);
        string temporaryPath = ConfigPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporaryPath, ConfigPath, overwrite: true);
    }

    public static bool StartsWithWindows()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue(RunValue) as string, StartupCommand, StringComparison.OrdinalIgnoreCase);
    }

    public static void SetStartup(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(RunValue, StartupCommand, RegistryValueKind.String);
        else
            key.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            string path = Path.Combine(DirectoryPath, "app.log");
            byte[] line = Encoding.UTF8.GetBytes($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}  {message}{Environment.NewLine}");
            using var log = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            if (log.Length + line.Length > LogLimitBytes)
                log.SetLength(0);
            log.Seek(0, SeekOrigin.End);
            log.Write(line);
        }
        catch (Exception error) when (IsStorageError(error))
        {
            // A read-only profile must not stop audio monitoring.
        }
    }

    public static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException;
}
