using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace TrulaAutoPause;

internal sealed record ProblemNotice(string Time, string Message);

internal static class AppFiles
{
    private const int LogLimitBytes = 2 * 1024 * 1024;
    private const int ProblemHistoryLimit = 20;
    private const string ProblemMarker = "Сбой: ";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "TrulaAutoPause";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrulaAutoPause");
    private static string ConfigPath => Path.Combine(DirectoryPath, "config.json");
    private static string LogPath => Path.Combine(DirectoryPath, "app.log");
    private static string StartupCommand => $"\"{Application.ExecutablePath}\" --tray";

    public static AppSettings Load() => Load(ConfigPath);

    internal static AppSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new AppSettings();

            var stored = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
            var settings = stored.Normalize() with { LegacyPassword = null, Password = ReadPassword(stored) };
            if (stored.LegacyPassword is not null || stored.LegacyInput is not null)
            {
                try
                {
                    Save(path, settings);
                }
                catch (Exception error) when (IsStorageError(error))
                {
                    Log($"Не удалось обновить формат config.json ({error.GetType().Name}).");
                }
            }
            return settings;
        }
        catch (Exception error) when (error is JsonException || IsStorageError(error))
        {
            Log($"Не удалось прочитать config.json ({error.GetType().Name}). Используются настройки по умолчанию.");
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings) => Save(ConfigPath, settings);

    internal static void Save(string path, AppSettings settings)
    {
        var stored = settings with
        {
            LegacyPassword = null,
            ProtectedPassword = settings.Password.Length == 0 ? settings.ProtectedPassword :
                Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(settings.Password), null,
                    DataProtectionScope.CurrentUser))
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(stored, JsonOptions));
        File.Move(temporaryPath, path, overwrite: true);
    }

    private static string ReadPassword(AppSettings stored)
    {
        if (string.IsNullOrEmpty(stored.ProtectedPassword))
            return stored.LegacyPassword ?? "";

        try
        {
            byte[] encrypted = Convert.FromBase64String(stored.ProtectedPassword);
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser));
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            Log("Windows не смогла прочитать сохранённый пароль OBS. Введите его заново в настройках.");
            return "";
        }
    }

    public static bool StartsWithWindows()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    public static void RepairStartupPath()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(RunValue) is string command &&
            !string.Equals(command, StartupCommand, StringComparison.OrdinalIgnoreCase))
            SetStartup(true);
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
            byte[] line = Encoding.UTF8.GetBytes($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}  {message}{Environment.NewLine}");
            using var log = new FileStream(LogPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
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

    public static void LogProblem(string message) => Log(ProblemMarker + message);

    public static ProblemNotice[] ReadRecentProblems() => ReadRecentProblems(LogPath);

    internal static ProblemNotice[] ReadRecentProblems(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var recent = new Queue<ProblemNotice>(ProblemHistoryLimit);
            while (reader.ReadLine() is { } line)
            {
                int separator = line.IndexOf("  ", StringComparison.Ordinal);
                if (separator < 0 || !line.AsSpan(separator + 2).StartsWith(ProblemMarker, StringComparison.Ordinal))
                    continue;

                if (recent.Count == ProblemHistoryLimit)
                    recent.Dequeue();
                recent.Enqueue(new ProblemNotice(line[..separator], line[(separator + 2 + ProblemMarker.Length)..]));
            }
            return recent.Reverse().ToArray();
        }
        catch (Exception error) when (IsStorageError(error))
        {
            return [];
        }
    }

    public static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException or CryptographicException;
}
