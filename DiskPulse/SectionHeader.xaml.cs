using System.Windows;
using System.Windows.Controls;

namespace DiskPulse;

public partial class SectionHeader : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(SectionHeader),
        new PropertyMetadata("", (d, e) => ((SectionHeader)d).TitleText.Text = (string)e.NewValue));

    public static readonly DependencyProperty Line1Property = DependencyProperty.Register(
        nameof(Line1), typeof(string), typeof(SectionHeader),
        new PropertyMetadata("", (d, e) => ((SectionHeader)d).Line1Text.Text = (string)e.NewValue));

    public static readonly DependencyProperty Line2Property = DependencyProperty.Register(
        nameof(Line2), typeof(string), typeof(SectionHeader),
        new PropertyMetadata("", (d, e) => ((SectionHeader)d).Line2Text.Text = (string)e.NewValue));

    public SectionHeader()
    {
        InitializeComponent();
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Line1
    {
        get => (string)GetValue(Line1Property);
        set => SetValue(Line1Property, value);
    }

    public string Line2
    {
        get => (string)GetValue(Line2Property);
        set => SetValue(Line2Property, value);
    }
}
