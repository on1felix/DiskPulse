using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DiskPulse;

/// <summary>
/// FLIP-анимация перестановок в DataGrid: запоминаем положение видимых строк
/// до обновления, после перестановки возвращаем их в старые координаты через
/// RenderTransform и плавно едем на новые места. Layout при этом не трогаем,
/// невидимые (виртуализированные) строки не анимируются.
/// </summary>
public static class DataGridMotion
{
    public sealed class Snapshot
    {
        internal readonly List<Entry> Entries = new();
    }

    internal readonly struct Entry
    {
        public Entry(DataGridRow row, object item, double layoutY)
        {
            Row = row;
            Item = item;
            LayoutY = layoutY;
        }

        public DataGridRow Row { get; }
        public object Item { get; }
        public double LayoutY { get; }
    }

    public static Snapshot Capture(DataGrid grid)
    {
        var snapshot = new Snapshot();
        if (grid == null || !Motion.Active) return snapshot;
        try { grid.UpdateLayout(); } catch { return snapshot; }

        // Идём по визуальному дереву, а не по всем элементам Items: при
        // тысячах строк ContainerFromItem для каждой — это заметная работа,
        // хотя реально созданы только видимые контейнеры.
        foreach (DataGridRow row in FindRows(grid))
        {
            if (!row.IsVisible) continue;
            object item = row.DataContext;
            if (item == null) continue;
            if (!TryLayoutY(grid, row, out double y)) continue;
            snapshot.Entries.Add(new Entry(row, item, y));
        }
        return snapshot;
    }

    private static IEnumerable<DataGridRow> FindRows(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is DataGridRow row)
            {
                yield return row;
                continue;
            }
            foreach (DataGridRow nested in FindRows(child))
                yield return nested;
        }
    }

    public static void Play(DataGrid grid, Snapshot snapshot, double durationMs)
    {
        if (grid == null || snapshot == null || snapshot.Entries.Count == 0) return;
        if (!Motion.Active) return;
        try { grid.UpdateLayout(); } catch { return; }

        foreach (Entry entry in snapshot.Entries)
        {
            DataGridRow row = entry.Row;
            if (!ReferenceEquals(row.DataContext, entry.Item)) continue;
            if (!row.IsVisible) continue;
            if (!TryLayoutY(grid, row, out double now)) continue;

            double delta = entry.LayoutY - now;
            if (Math.Abs(delta) < 0.5) continue;

            double current = Offset(row);
            if (row.RenderTransform is not TranslateTransform transform)
            {
                transform = new TranslateTransform();
                row.RenderTransform = transform;
            }

            // Продолжаем с текущего визуального смещения, если прошлая
            // анимация ещё не закончилась.
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = current + delta;

            var animation = new DoubleAnimation
            {
                To = 0,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                EasingFunction = Motion.EaseOut,
                FillBehavior = FillBehavior.HoldEnd,
            };
            transform.BeginAnimation(TranslateTransform.YProperty, animation);
        }
    }

    private static double Offset(DataGridRow row) =>
        row.RenderTransform is TranslateTransform transform ? transform.Y : 0;

    private static bool TryLayoutY(DataGrid grid, DataGridRow row, out double y)
    {
        y = 0;
        try
        {
            // TransformToAncestor включает RenderTransform строки — вычитаем
            // его, чтобы получить «раскладочную» координату без смещения.
            y = row.TransformToAncestor(grid).Transform(new Point(0, 0)).Y - Offset(row);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
