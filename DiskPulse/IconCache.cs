using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DiskPulse;

/// <summary>Иконки exe/файлов через оболочку Windows, с кэшем по пути.</summary>
public static class IconCache
{
    private static readonly Dictionary<string, ImageSource> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource Get(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (Cache.TryGetValue(path, out ImageSource cached)) return cached;

        ImageSource image = null;
        try
        {
            if (File.Exists(path))
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (icon != null)
                {
                    image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle,
                        Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    image.Freeze();
                }
            }
        }
        catch { image = null; }

        if (Cache.Count > 2000) Cache.Clear();
        Cache[path] = image;
        return image;
    }
}
