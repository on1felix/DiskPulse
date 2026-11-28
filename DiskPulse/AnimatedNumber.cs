using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace DiskPulse;

/// <summary>
/// Число, которое плавно «набирается» до нового значения. Форматирование
/// остаётся прежним (Format.Bytes/Speed/Count), поэтому карточки, верхняя
/// строка и таблица показывают одни и те же единицы.
/// </summary>
public sealed class AnimatedNumber : TextBlock
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(object), typeof(AnimatedNumber),
        new FrameworkPropertyMetadata(null, OnValueChanged));

    public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(
        nameof(Mode), typeof(NumberMode), typeof(AnimatedNumber),
        new FrameworkPropertyMetadata(NumberMode.Bytes, OnRenderPropertyChanged));

    public static readonly DependencyProperty PrefixProperty = DependencyProperty.Register(
        nameof(Prefix), typeof(string), typeof(AnimatedNumber),
        new FrameworkPropertyMetadata("", OnRenderPropertyChanged));

    public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(
        nameof(Suffix), typeof(string), typeof(AnimatedNumber),
        new FrameworkPropertyMetadata("", OnRenderPropertyChanged));

    public static readonly DependencyProperty StaticTextProperty = DependencyProperty.Register(
        nameof(StaticText), typeof(string), typeof(AnimatedNumber),
        new FrameworkPropertyMetadata(null, OnStaticTextChanged));

    public static readonly DependencyProperty AnimateOnFirstValueProperty = DependencyProperty.Register(
        nameof(AnimateOnFirstValue), typeof(bool), typeof(AnimatedNumber),
        new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty DurationMsProperty = DependencyProperty.Register(
        nameof(DurationMs), typeof(double), typeof(AnimatedNumber),
        new FrameworkPropertyMetadata(0d));

    public static readonly DependencyProperty FormatStringProperty = DependencyProperty.Register(
        nameof(FormatString), typeof(string), typeof(AnimatedNumber),
        new FrameworkPropertyMetadata("0.#", OnRenderPropertyChanged));

    private static readonly DependencyProperty DisplayProperty = DependencyProperty.Register(
        "Display", typeof(double), typeof(AnimatedNumber),
        new FrameworkPropertyMetadata(0d, OnDisplayChanged));

    private double _target = double.NaN;
    private bool _hasValue;

    public AnimatedNumber()
    {
        DataContextChanged += (_, _) => Reset();
        Unloaded += (_, _) => BeginAnimation(DisplayProperty, null);
    }

    public object Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public NumberMode Mode { get => (NumberMode)GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
    public string Prefix { get => (string)GetValue(PrefixProperty); set => SetValue(PrefixProperty, value); }
    public string Suffix { get => (string)GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }
    public string StaticText { get => (string)GetValue(StaticTextProperty); set => SetValue(StaticTextProperty, value); }
    public bool AnimateOnFirstValue { get => (bool)GetValue(AnimateOnFirstValueProperty); set => SetValue(AnimateOnFirstValueProperty, value); }
    public double DurationMs { get => (double)GetValue(DurationMsProperty); set => SetValue(DurationMsProperty, value); }
    public string FormatString { get => (string)GetValue(FormatStringProperty); set => SetValue(FormatStringProperty, value); }

    private double Display => (double)GetValue(DisplayProperty);

    /// <summary>Контейнер переиспользован другой строкой — показываем значение сразу.</summary>
    private void Reset()
    {
        _hasValue = false;
        BeginAnimation(DisplayProperty, null);
        SetDisplay(_target);
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (AnimatedNumber)d;
        control._target = ToDouble(e.NewValue);
        control.MoveTo(control._target);
    }

    private static void OnDisplayChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((AnimatedNumber)d).Render();

    private static void OnRenderPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((AnimatedNumber)d).Render();

    private static void OnStaticTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (AnimatedNumber)d;
        if (!string.IsNullOrEmpty(control.StaticText))
            control.BeginAnimation(DisplayProperty, null);
        control.Render();
    }

    private void MoveTo(double target)
    {
        if (double.IsNaN(target))
        {
            _hasValue = false;
            BeginAnimation(DisplayProperty, null);
            Render();
            return;
        }

        bool first = !_hasValue;
        _hasValue = true;

        // Если текст всё равно не изменится (округление до десятых),
        // анимация не нужна — просто фиксируем точное значение.
        if (!Motion.Active || (first && !AnimateOnFirstValue) || SameText(Display, target))
        {
            SnapTo(target);
            return;
        }

        if (first && AnimateOnFirstValue) SetDisplay(0);

        double duration = DurationMs > 0 ? DurationMs : Motion.NumberMs;
        var animation = new DoubleAnimation
        {
            From = Display,
            To = target,
            Duration = TimeSpan.FromMilliseconds(duration),
            EasingFunction = Motion.EaseOut,
            FillBehavior = FillBehavior.HoldEnd,
        };
        BeginAnimation(DisplayProperty, animation);
    }

    private void SnapTo(double value)
    {
        BeginAnimation(DisplayProperty, null);
        SetDisplay(value);
    }

    private void SetDisplay(double value)
    {
        SetValue(DisplayProperty, value);
    }

    private bool SameText(double from, double to) => FormatValue(from) == FormatValue(to);

    private void Render()
    {
        if (!string.IsNullOrEmpty(StaticText))
        {
            Text = StaticText;
            return;
        }
        if (double.IsNaN(_target) && !_hasValue)
        {
            Text = "—";
            return;
        }
        Text = (Prefix ?? "") + FormatValue(Display) + (Suffix ?? "");
    }

    private string FormatValue(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) value = 0;
        return Mode switch
        {
            NumberMode.Bytes => Format.Bytes(value),
            NumberMode.Speed => Format.Speed(value),
            NumberMode.Count => Format.Count((long)Math.Round(value)),
            _ => value.ToString(FormatString, CultureInfo.CurrentCulture),
        };
    }

    private static double ToDouble(object value)
    {
        return value switch
        {
            null => double.NaN,
            double d => d,
            float f => f,
            decimal m => (double)m,
            long l => l,
            int i => i,
            short s => s,
            byte b => b,
            _ => double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                                 NumberStyles.Any, CultureInfo.InvariantCulture, out double parsed)
                ? parsed
                : double.NaN,
        };
    }
}
