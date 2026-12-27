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
    public bool RememberToken { get; set; } = true;
    public string OutputDirectory { get; set; } = GetDefaultRecordingsDir();
    public bool ExportMono { get; set; } = false;
    public AudioExportFormat ExportFormat { get; set; } = AudioExportFormat.Flac;
    public bool KeepOriginalWav { get; set; } = false;
    public ulong? LastGuildId { get; set; }
    public ulong? LastChannelId { get; set; }

    public static string ConfigFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KookMultitrackRecorder",
        "config.json");

    public static string GetDefaultRecordingsDir() =>
        Path.Combine(AppContext.BaseDirectory, "recordings");

    public string GetDecryptedToken()
    {
        if (string.IsNullOrWhiteSpace(EncryptedBotToken))
            return string.Empty;

        try
        {
            byte[] cipher = Convert.FromBase64String(EncryptedBotToken);
            byte[] plain = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void SetToken(string plainToken)
    {
        if (!RememberToken || string.IsNullOrWhiteSpace(plainToken))
        {
            EncryptedBotToken = string.Empty;
            return;
        }

        byte[] plain = Encoding.UTF8.GetBytes(plainToken.Trim());
        byte[] cipher = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        EncryptedBotToken = Convert.ToBase64String(cipher);
    }

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigFilePath))
            {
                string json = File.ReadAllText(ConfigFilePath);
                AppConfig? loaded = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.OutputDirectory))
                        loaded.OutputDirectory = GetDefaultRecordingsDir();

                    // One-time migration from older configs -> stereo lossless FLAC (Mid-Side keeps mono tiny)
                    if (loaded.ConfigVersion < CurrentConfigVersion)
                    {
                        loaded.ConfigVersion = CurrentConfigVersion;
                        loaded.ExportMono = false;
                        loaded.ExportFormat = FlacExporter.IsFfmpegAvailable()
                            ? AudioExportFormat.Flac
                            : AudioExportFormat.Wav;
                        loaded.KeepOriginalWav = false;
                        loaded.Save();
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

    public void Save()
    {
        string? dir = Path.GetDirectoryName(ConfigFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        ConfigVersion = CurrentConfigVersion;
        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(ConfigFilePath, json);
    }
}
