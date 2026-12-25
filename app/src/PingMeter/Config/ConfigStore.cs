using System.Text.Json;
using System.Text.Json.Serialization;

namespace PingMeter.Config;

public static class ConfigStore
{
    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PingMeter");

    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    /// <summary>The previous good settings, kept by <see cref="Save"/>.</summary>
    private static readonly string BackupPath = FilePath + ".bak";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <param name="problem">What to tell the user when the settings file was unusable; otherwise null.</param>
    public static AppConfig Load(out string? problem)
    {
        problem = null;
        bool existed = File.Exists(FilePath) || File.Exists(BackupPath);
        if (TryRead(FilePath) is { } config)
            return config;
        if (TryRead(BackupPath) is { } backup)
        {
            problem = "Your settings file couldn't be read, so PingMeter went back to the last good copy.";
            return backup;
        }
        if (existed)
            problem = "Your settings file couldn't be read, so PingMeter is using the default settings.";
        return new AppConfig();
    }

    private static AppConfig? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Options);
            config?.Normalize();
            return config;
        }
        catch
        {
            return null; // corrupt or unreadable
        }
    }

    public static void Save(AppConfig config)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            // Write the whole file to disk under another name, then swap it in: a crash or
            // power cut mid-save can then never leave a half-written settings.json.
            string temp = FilePath + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, config, Options);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(FilePath))
                File.Replace(temp, FilePath, BackupPath, ignoreMetadataErrors: true);
            else
                File.Move(temp, FilePath);
        }
        catch
        {
            // saving is best-effort; never take the app down over it
        }
    }
}
