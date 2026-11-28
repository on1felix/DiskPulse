using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiskPulse;

/// <summary>
/// Настройки DiskPulse. Имена полей совпадают с прежней версией
/// (disk_monitor_settings.json), поэтому пользовательские настройки не теряются.
/// </summary>
public sealed class Settings
{
    [JsonPropertyName("update_interval")]
    public double UpdateInterval { get; set; } = 1.0;

    [JsonPropertyName("files_update_interval")]
    public double FilesUpdateInterval { get; set; } = 2.0;

    [JsonPropertyName("close_to_tray")]
    public bool CloseToTray { get; set; } = true;

    [JsonPropertyName("start_minimized")]
    public bool StartMinimized { get; set; }

    [JsonPropertyName("autostart")]
    public bool Autostart { get; set; } = true;

    [JsonPropertyName("watch_enabled")]
    public bool WatchEnabled { get; set; } = true;

    [JsonPropertyName("watch_drive")]
    public string WatchDrive { get; set; } = "";

    [JsonPropertyName("economy_mode")]
    public bool EconomyMode { get; set; } = true;

    [JsonPropertyName("economy_multiplier")]
    public int EconomyMultiplier { get; set; } = 5;

    /// <summary>0 = журнал пишется только при выходе (новое умолчание).</summary>
    [JsonPropertyName("autosave_minutes")]
    public int AutosaveMinutes { get; set; }

    [JsonPropertyName("settings_version")]
    public int SettingsVersion { get; set; } = 2;

    [JsonPropertyName("window_size")]
    public int[] WindowSize { get; set; } = { 1320, 760 };

    [JsonPropertyName("ui_theme")]
    public string Theme { get; set; } = "dark";
}

public static class SettingsStore
{
    public static readonly string DataDir = ResolveDataDir();
    public static readonly string SettingsFile = Path.Combine(DataDir, "disk_monitor_settings.json");
    public static readonly string StatsFile = Path.Combine(DataDir, "disk_monitor_stats.log");
    public static readonly string SessionsFile = Path.Combine(DataDir, "disk_monitor_sessions.json");

    private static readonly HashSet<string> OwnFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        SettingsFile, StatsFile, SessionsFile
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static string ResolveDataDir()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(baseDir))
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string dir = Path.Combine(baseDir, "DiskPulse");
        try { Directory.CreateDirectory(dir); }
        catch { dir = AppContext.BaseDirectory; }
        return dir;
    }

    public static bool IsOwnFile(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { return OwnFiles.Contains(Path.GetFullPath(path)); }
        catch { return false; }
    }

    public static Settings Load()
    {
        Settings settings = new();
        try
        {
            if (File.Exists(SettingsFile))
            {
                string json = File.ReadAllText(SettingsFile, Encoding.UTF8);
                Settings loaded = JsonSerializer.Deserialize<Settings>(json, JsonOptions);
                if (loaded != null) settings = loaded;
            }
        }
        catch
        {
            // Битый файл — начинаем с умолчаний, как и прежняя версия.
        }

        // Схема 2: у старых установок автосохранение было включено каждые 10 минут.
        // Переводим один раз на «только при выходе».
        if (settings.SettingsVersion < 2) settings.AutosaveMinutes = 0;

        settings.SettingsVersion = 2;

        settings.WatchDrive = DiskInfo.NormalizeDrive(settings.WatchDrive);
        var drives = DiskInfo.ListDrives();
        if (drives.Count > 0 && !drives.Contains(settings.WatchDrive))
            settings.WatchDrive = drives[0];

        if (settings.WindowSize == null || settings.WindowSize.Length < 2)
            settings.WindowSize = new[] { 1320, 760 };
        if (settings.Theme != "light") settings.Theme = "dark";
        return settings;
    }

    public static void Save(Settings settings)
    {
        try
        {
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            string temp = SettingsFile + ".tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, SettingsFile, true);
        }
        catch
        {
            // Настройки — не повод падать.
        }
    }
}
