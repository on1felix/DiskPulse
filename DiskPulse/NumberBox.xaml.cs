using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DiskPulse;

public partial class NumberBox : UserControl
{
    private static readonly Regex Allowed = new(@"^[0-9]*[.,]?[0-9]*$");

    private double _value;
    private bool _ready;

    public NumberBox()
    {
        InitializeComponent();
        _ready = true;
        Render();
    }

    public double Minimum { get; set; }
    public double Maximum { get; set; } = 100;
    public double Step { get; set; } = 1;
    public string Suffix { get; set; } = "";
    public string Format { get; set; } = "0.#";
    public string SpecialZero { get; set; }

    public event Action<double> ValueChanged;

    public double Value
    {
        get => _value;
        set
        {
            double clamped = Math.Clamp(value, Minimum, Maximum);
            if (Math.Abs(clamped - _value) < 0.0001 && _ready)
            {
                Render();
                return;
            }
            _value = clamped;
            Render();
            ValueChanged?.Invoke(_value);
        }
    }

    /// <summary>Задать значение без вызова ValueChanged (первичная загрузка).</summary>
    public void SetSilent(double value)
    {
        _value = Math.Clamp(value, Minimum, Maximum);
        Render();
    }

    private void Render()
    {
        if (!_ready) return;
        if (_value == 0 && !string.IsNullOrEmpty(SpecialZero))
        {
            Field.Text = SpecialZero;
            Field.Foreground = Theme.Brush("Ink3");
        }
        else
        {
            Field.Text = _value.ToString(Format, CultureInfo.CurrentCulture) + Suffix;
            Field.Foreground = Theme.Brush("Ink1");
        }
    }

    private void Commit()
    {
        string text = Field.Text ?? "";
        if (text.EndsWith(Suffix, StringComparison.Ordinal))
            text = text.Substring(0, text.Length - Suffix.Length);
        text = text.Trim().Replace(',', '.');
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            Value = parsed;
        else
            Render();
    }

    private void Field_PreviewTextInput(object sender, TextCompositionEventArgs e) =>
        e.Handled = !Allowed.IsMatch(e.Text ?? "");

    private void Field_LostFocus(object sender, RoutedEventArgs e) => Commit();

    private void Field_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Commit();
            Keyboard.ClearFocus();
        }
        else if (e.Key == Key.Up)
        {
            Value += Step;
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            Value -= Step;
            e.Handled = true;
        }
    }

    private void Up_Click(object sender, RoutedEventArgs e) => Value += Step;

    private void Down_Click(object sender, RoutedEventArgs e) => Value -= Step;
}
