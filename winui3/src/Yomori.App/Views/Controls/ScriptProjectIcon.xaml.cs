using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Yomori.Services;

namespace Yomori.Views.Controls;

public sealed partial class ScriptProjectIcon : UserControl
{
    public static readonly DependencyProperty ProjectIdProperty = DependencyProperty.Register(
        nameof(ProjectId), typeof(string), typeof(ScriptProjectIcon), new PropertyMetadata(null, OnIdentityChanged));
    public static readonly DependencyProperty TaskNameProperty = DependencyProperty.Register(
        nameof(TaskName), typeof(string), typeof(ScriptProjectIcon), new PropertyMetadata(null, OnIdentityChanged));
    public static readonly DependencyProperty ScriptPathProperty = DependencyProperty.Register(
        nameof(ScriptPath), typeof(string), typeof(ScriptProjectIcon), new PropertyMetadata(null, OnIdentityChanged));

    private bool _loaded;
    private int _loadRequest;
    private string? _displayedProject;

    public ScriptProjectIcon()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            ScriptAdaptationUpdates.IconsChanged += OnIconsChanged;
            ScriptAdaptationUpdates.LibraryChanged += OnIconsChanged;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            ScriptAdaptationUpdates.IconsChanged -= OnIconsChanged;
            ScriptAdaptationUpdates.LibraryChanged -= OnIconsChanged;
            _loadRequest++;
        };
    }

    public string? ProjectId
    {
        get => (string?)GetValue(ProjectIdProperty);
        set => SetValue(ProjectIdProperty, value);
    }

    public string? TaskName
    {
        get => (string?)GetValue(TaskNameProperty);
        set => SetValue(TaskNameProperty, value);
    }

    public string? ScriptPath
    {
        get => (string?)GetValue(ScriptPathProperty);
        set => SetValue(ScriptPathProperty, value);
    }

    private static void OnIdentityChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((ScriptProjectIcon)sender).Refresh();

    private void OnIconsChanged() => DispatcherQueue.TryEnqueue(Refresh);

    private async void Refresh()
    {
        if (!_loaded) return;
        var request = ++_loadRequest;
        var id = ScriptProjectIcons.ResolveProjectId(ProjectId, TaskName, ScriptPath);
        var queue = DispatcherQueue;
        if (!string.Equals(_displayedProject, id, StringComparison.OrdinalIgnoreCase))
        {
            _displayedProject = id;
            ProjectImage.Source = null;
            Fallback.Visibility = Visibility.Visible;
        }
        var image = await ScriptProjectIcons.ForProject(id);
        if (queue.HasThreadAccess) Assign();
        else queue.TryEnqueue(Assign);

        void Assign()
        {
            if (!_loaded || request != _loadRequest || ReferenceEquals(ProjectImage.Source, image)) return;
            Fallback.Visibility = image is BitmapImage { PixelWidth: > 0 } ? Visibility.Collapsed : Visibility.Visible;
            ProjectImage.Source = image;
        }
    }

    private void OnImageOpened(object sender, RoutedEventArgs e) => Fallback.Visibility = Visibility.Collapsed;
}
