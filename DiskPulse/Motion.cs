using System.Windows;
using System.Windows.Media.Animation;

namespace DiskPulse;

/// <summary>Как форматировать анимируемое число.</summary>
public enum NumberMode
{
    Bytes,
    Speed,
    Count,
    Plain,
}

/// <summary>
/// Единые длительности и кривые анимаций. Длительности подстраиваются под
/// частоту обновления монитора, чтобы числа успевали дойти до цели до
/// следующего замера и не «копили» отставание.
/// </summary>
public static class Motion
{
    public static double NumberMs { get; private set; } = 700;
    public static double RowMs { get; private set; } = 250;
    public static double ActivityMs { get; private set; } = 400;

    public const double PageMs = 200;
    public const double FadeMs = 200;

    public static IEasingFunction EaseOut { get; } =
        new CubicEase { EasingMode = EasingMode.EaseOut };

    /// <summary>Окно на экране; в трее и при сворачивании анимации не нужны.</summary>
    public static bool Visible { get; set; } = true;

    /// <summary>Системная настройка «уменьшить движение».</summary>
    public static bool SystemAllows => SystemParameters.ClientAreaAnimation;

    public static bool Active => Visible && SystemAllows;

    public static void Configure(double updateInterval)
    {
        double ms = Math.Max(300, updateInterval * 1000);
        NumberMs = Math.Clamp(ms * 0.7, 150, 900);
        RowMs = Math.Clamp(ms * 0.3, 110, 320);
        ActivityMs = Math.Clamp(ms * 0.5, 180, 500);
    }

    public static void Animate(Animatable target, DependencyProperty property, double to,
                               double durationMs, IEasingFunction easing = null)
    {
        if (target == null) return;
        var animation = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = easing ?? EaseOut,
            FillBehavior = FillBehavior.HoldEnd,
        };
        target.BeginAnimation(property, animation);
    }
}
