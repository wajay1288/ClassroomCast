using System.IO;
using System.Text.Json;

namespace ClassroomCast.Teacher.Core;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string DataDir { get; } =
        Path.Combine(AppContext.BaseDirectory, "data");

    public static string SharedDir { get; } =
        Path.Combine(DataDir, "shared");

    public static string DefaultRecordDir { get; } =
        Path.Combine(DataDir, "recordings");

    private static string SettingsPath => Path.Combine(DataDir, "settings.json");

    static SettingsStore()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(SharedDir);
        Directory.CreateDirectory(DefaultRecordDir);
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                if (s != null) return s;
            }
        }
        catch { /* 损坏的配置回退到默认值 */ }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOpts));
        }
        catch { }
    }
}
