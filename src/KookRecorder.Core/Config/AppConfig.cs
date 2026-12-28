using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KookRecorder.Core.Audio;
using KookRecorder.Core.Models;

namespace KookRecorder.Core.Config;

public sealed class AppConfig
{
    public const int CurrentConfigVersion = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public int ConfigVersion { get; set; } = CurrentConfigVersion;
    public string EncryptedBotToken { get; set; } = string.Empty;
    public string PlainBotToken { get; set; } = string.Empty;
    public bool RememberToken { get; set; } = true;
    public bool AutoConnectOnStartup { get; set; } = false;
    public string OutputDirectory { get; set; } = GetDefaultRecordingsDir();
    public bool ExportMono { get; set; } = false;
    public AudioExportFormat ExportFormat { get; set; } = AudioExportFormat.Flac;
    public bool KeepOriginalWav { get; set; } = false;
    public int SliceDurationMinutes { get; set; } = 60;
    public ulong? LastGuildId { get; set; }
    public ulong? LastChannelId { get; set; }

    public static string GetConfigFilePath(string? customAppDataDir = null)
    {
        string dir = !string.IsNullOrWhiteSpace(customAppDataDir)
            ? customAppDataDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "KookMultitrackRecorder");
        return Path.Combine(dir, "config.json");
    }

    public static string ConfigFilePath => GetConfigFilePath();

    public static string GetDefaultRecordingsDir() =>
        Path.Combine(AppContext.BaseDirectory, "recordings");

    public string GetDecryptedToken()
    {
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(EncryptedBotToken))
        {
            string? decrypted = TryUnprotectWindows(EncryptedBotToken);
            if (!string.IsNullOrEmpty(decrypted))
                return decrypted;
        }

        return PlainBotToken ?? string.Empty;
    }

    public void SetToken(string plainToken)
    {
        if (!RememberToken || string.IsNullOrWhiteSpace(plainToken))
        {
            EncryptedBotToken = string.Empty;
            PlainBotToken = string.Empty;
            return;
        }

        string trimmed = plainToken.Trim();
        if (OperatingSystem.IsWindows())
        {
            EncryptedBotToken = ProtectWindows(trimmed);
            PlainBotToken = string.Empty;
        }
        else
        {
            EncryptedBotToken = string.Empty;
            PlainBotToken = trimmed;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string ProtectWindows(string plainText)
    {
        byte[] plain = Encoding.UTF8.GetBytes(plainText);
        byte[] cipher = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(cipher);
    }

    [SupportedOSPlatform("windows")]
    private static string? TryUnprotectWindows(string base64Cipher)
    {
        try
        {
            byte[] cipher = Convert.FromBase64String(base64Cipher);
            byte[] plain = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    public static AppConfig Load(string? customAppDataDir = null)
    {
        string configPath = GetConfigFilePath(customAppDataDir);
        try
        {
            if (File.Exists(configPath))
            {
                string json = File.ReadAllText(configPath);
                AppConfig? loaded = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.OutputDirectory))
                        loaded.OutputDirectory = GetDefaultRecordingsDir();

                    if (loaded.SliceDurationMinutes is not (0 or 30 or 60 or 120))
                        loaded.SliceDurationMinutes = 60;

                    if (loaded.ConfigVersion < CurrentConfigVersion)
                    {
                        loaded.ConfigVersion = CurrentConfigVersion;
                        loaded.ExportMono = false;
                        loaded.ExportFormat = FlacExporter.IsFfmpegAvailable()
                            ? AudioExportFormat.Flac
                            : AudioExportFormat.Wav;
                        loaded.KeepOriginalWav = false;
                        loaded.Save(customAppDataDir);
                    }

                    return loaded;
                }
            }
        }
        catch
        {
            // Fallback to defaults if config is corrupted
        }

        return new AppConfig
        {
            ExportFormat = FlacExporter.IsFfmpegAvailable() ? AudioExportFormat.Flac : AudioExportFormat.Wav
        };
    }

    public void Save(string? customAppDataDir = null)
    {
        string configPath = GetConfigFilePath(customAppDataDir);
        string? dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        ConfigVersion = CurrentConfigVersion;
        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(configPath, json);

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(configPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Ignore if mounted volume filesystem (e.g. Windows/SMB bind mount) does not support chmod
            }
        }
    }
}
