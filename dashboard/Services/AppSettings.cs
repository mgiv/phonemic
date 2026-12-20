using System;
using System.IO;
using System.Text.Json;

namespace Phonemic.Services;

public sealed class AppSettings
{
    public int Port { get; set; } = 8765;
    public bool Https { get; set; } = true;
    public bool PlayAudio { get; set; } = true;
    public string Device { get; set; } = string.Empty;
    public bool RecordSystemAudio { get; set; } = true;
    public bool Camera { get; set; } = true;
    public string SystemAudioDevice { get; set; } = string.Empty;
    public bool CloseToTray { get; set; } = true;
    public double ClipSeconds { get; set; } = 30;

    private static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Phonemic");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    /// <summary>Recordings and clips live in Documents so they are easy to find.</summary>
    public static string DataFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Phonemic");

    public static string RecordingsFolder => Path.Combine(DataFolder, "recordings");

    public static string ClipsFolder => Path.Combine(DataFolder, "clips");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
                if (settings is not null)
                {
                    settings.Port = Math.Clamp(settings.Port, 1024, 65535);
                    settings.ClipSeconds = Math.Clamp(settings.ClipSeconds, 1, 600);
                    settings.Device ??= string.Empty;
                    settings.SystemAudioDevice ??= string.Empty;
                    return settings;
                }
            }
        }
        catch
        {
            // Corrupt settings fall back to defaults.
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Settings are best effort.
        }
    }
}
