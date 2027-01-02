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
            App.PageModels.Adaptations.IconsChanged += OnIconsChanged;
            App.PageModels.Adaptations.LibraryChanged += OnIconsChanged;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            App.PageModels.Adaptations.IconsChanged -= OnIconsChanged;
            App.PageModels.Adaptations.LibraryChanged -= OnIconsChanged;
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

    private void OnIconsChanged(string correlation)
    {
        if (!DispatcherQueue.TryEnqueue(() => Refresh(correlation)))
            FailureLog.Write("script-icon.enqueue-refresh", correlation: correlation, level: FailureLog.Level.Warning);
    }

    private async void Refresh(string? correlation = null)
    {
        if (!_loaded) return;
        try
        {
            var request = ++_loadRequest;
            var id = ScriptProjectIcons.ResolveProjectId(ProjectId, TaskName, ScriptPath);
            var queue = DispatcherQueue;
            if (!string.Equals(_displayedProject, id, StringComparison.OrdinalIgnoreCase))
            {
                _displayedProject = id;
                ProjectImage.Source = null;
                Fallback.Visibility = Visibility.Visible;
            }
            var image = await ScriptProjectIcons.ForProject(id, correlation);
            if (queue.HasThreadAccess) Assign();
            else if (!queue.TryEnqueue(Assign)) FailureLog.Write("script-icon.enqueue-image", correlation: correlation, level: FailureLog.Level.Warning);

            void Assign()
            {
                try
                {
                    if (!_loaded || request != _loadRequest || ReferenceEquals(ProjectImage.Source, image)) return;
                    Fallback.Visibility = image is BitmapImage { PixelWidth: > 0 } ? Visibility.Collapsed : Visibility.Visible;
                    ProjectImage.Source = image;
                }
                catch (Exception error) { FailureLog.Write("script-icon.assign-image", error, correlation); }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("script-icon.refresh", error, correlation);
        }
    }

    private void OnImageOpened(object sender, RoutedEventArgs e) => Fallback.Visibility = Visibility.Collapsed;
}
