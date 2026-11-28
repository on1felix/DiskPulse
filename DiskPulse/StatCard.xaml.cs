using System.Windows;
using System.Windows.Controls;

namespace DiskPulse;

public partial class StatCard : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(StatCard),
        new PropertyMetadata("", (d, e) => ((StatCard)d).TitleText.Text = (string)e.NewValue));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(string), typeof(StatCard),
        new PropertyMetadata("—", (d, e) => ((StatCard)d).ShowText((string)e.NewValue)));

    public static readonly DependencyProperty SubProperty = DependencyProperty.Register(
        nameof(Sub), typeof(string), typeof(StatCard),
        new PropertyMetadata("", (d, e) => ((StatCard)d).ShowSubText((string)e.NewValue)));

    public StatCard()
    {
        InitializeComponent();
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Value
    {
        get => (string)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public string Sub
    {
        get => (string)GetValue(SubProperty);
        set => SetValue(SubProperty, value);
    }

    /// <summary>Обычный текст вместо числа (например, «АКТИВНО»).</summary>
    public void ShowText(string text)
    {
        NumberText.Visibility = Visibility.Collapsed;
        ValueText.Visibility = Visibility.Visible;
        ValueText.Text = text ?? "";
    }

    public void ShowBytes(double value) => ShowNumber(value, NumberMode.Bytes);
    public void ShowSpeed(double value) => ShowNumber(value, NumberMode.Speed);
    public void ShowCount(double value) => ShowNumber(value, NumberMode.Count);

    private void ShowNumber(double value, NumberMode mode)
    {
        ValueText.Visibility = Visibility.Collapsed;
        NumberText.Visibility = Visibility.Visible;
        NumberText.Mode = mode;
        NumberText.Value = value;
    }

    public void ShowSubText(string text)
    {
        SubLine.Visibility = Visibility.Collapsed;
        string value = text ?? "";
        SubText.Text = value;
        SubText.Visibility = value.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowSubBytes(double value, string prefix)
    {
        SubText.Visibility = Visibility.Collapsed;
        SubLine.Visibility = Visibility.Visible;
        SubPrefixText.Text = prefix ?? "";
        SubNumberText.Mode = NumberMode.Bytes;
        SubNumberText.Value = value;
    }
}
