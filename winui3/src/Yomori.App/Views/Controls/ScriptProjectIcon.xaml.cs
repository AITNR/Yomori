using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Yomori.Views.Controls;

public sealed partial class ScriptProjectIcon : UserControl
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(ImageSource), typeof(ScriptProjectIcon), new PropertyMetadata(null, OnSourceChanged));

    public ScriptProjectIcon() => InitializeComponent();

    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    private static void OnSourceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var icon = (ScriptProjectIcon)sender;
        icon.Fallback.Visibility = Visibility.Visible;
        icon.ProjectImage.Source = (ImageSource?)args.NewValue;
    }

    private void OnImageOpened(object sender, RoutedEventArgs e) => Fallback.Visibility = Visibility.Collapsed;
}
