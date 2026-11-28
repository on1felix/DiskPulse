using System.Windows;
using System.Windows.Media;

namespace DiskPulse;

/// <summary>
/// Тема DiskPulse в языке Pulse PC: бумага и тушь, красный акцент, квадратные формы.
/// Тёмная палитра на шаг темнее, чем в Pulse PC; светлая — тот же «Чертёж».
/// Все цвета живут в одном месте и подменяются в App.xaml до первого окна.
/// </summary>
public static class Theme
{
    public const string SettingKey = "ui.theme";

    public static bool Dark { get; private set; } = true;
    public static string Code => Dark ? "dark" : "light";

    private static readonly Dictionary<string, (string Light, string Dark)> Colors = new()
    {
        ["Base"] = ("#F2EEE5", "#171614"),
        ["Raised"] = ("#F8F5EE", "#1F1E1B"),
        ["Track"] = ("#E9E4D8", "#2A2824"),
        ["Line"] = ("#CFC7B8", "#35322C"),
        ["LineStrong"] = ("#A39B8C", "#55504A"),
        ["Ink1"] = ("#1A1917", "#EDE8DE"),
        ["Ink2"] = ("#45423C", "#C3BCAF"),
        ["Ink3"] = ("#6F6A60", "#948D80"),
        ["Ink4"] = ("#A8A194", "#665F55"),
        ["Accent"] = ("#C23B22", "#E2583B"),
        ["RedHover"] = ("#A93219", "#EE6D51"),
        ["RedPressed"] = ("#8F2914", "#C9472D"),
        ["RedTint"] = ("#F3DFD6", "#3A241E"),
        ["Warn"] = ("#95580F", "#DDA24B"),
        ["Bad"] = ("#9E1B32", "#EC6479"),
        ["OnRed"] = ("#FBF8F2", "#FFF9F2"),
        ["WindowEdge"] = ("#BDB5A6", "#3F3B35"),
    };

    public static void Init(string setting)
    {
        // По умолчанию — тёмная, как просили: чуть темнее Pulse PC.
        Dark = setting != "light";
    }

    private static readonly Dictionary<string, Brush> BrushCache = new();

    public static Color ColorOf(string key) =>
        (Color)ColorConverter.ConvertFromString(
            Colors.TryGetValue(key, out var c) ? (Dark ? c.Dark : c.Light) : "#FF00FF");

    public static Brush Brush(string key)
    {
        if (BrushCache.TryGetValue(key, out var cached)) return cached;
        var b = new SolidColorBrush(ColorOf(key));
        b.Freeze();
        BrushCache[key] = b;
        return b;
    }

    /// <summary>Перекрашивает кисти App.xaml под выбранную тему (DynamicResource подхватит цвет).</summary>
    public static void Apply(ResourceDictionary resources)
    {
        BrushCache.Clear();
        foreach (var (key, _) in Colors)
        {
            if (!resources.Contains(key)) continue;
            if (resources[key] is SolidColorBrush brush)
            {
                if (brush.IsFrozen) resources[key] = new SolidColorBrush(ColorOf(key));
                else brush.Color = ColorOf(key);
            }
        }
    }
}
