using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private Action<string>? _selectWorkspaceSection;
    internal void SelectWorkspaceSection(string key) => _selectWorkspaceSection?.Invoke(key);

    // Only mount controls owned by the connected workspace. The full XAML constructor
    // binds production settings, starts device checks and subscribes to global services.
    internal SettingsPage(IReadOnlyList<(string Key, string Title, StackPanel Panel)> sections)
    {
        var root = new Grid { ColumnSpacing = 16, Padding = new Thickness(4, 8, 4, 8) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(144) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var nav = new ListView { SelectionMode = ListViewSelectionMode.Single, VerticalAlignment = VerticalAlignment.Top,
            ItemsSource = sections.Select(section => section.Title).ToArray() };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(nav, "工作区设置分类");
        root.Children.Add(nav);
        foreach (var section in sections)
        {
            section.Panel.Visibility = Visibility.Collapsed;
            Grid.SetColumn(section.Panel, 1);
            root.Children.Add(section.Panel);
        }
        nav.SelectionChanged += (_, _) =>
        {
            if (nav.SelectedIndex < 0) return;
            CancelSectionAnimation();
            var selected = sections[nav.SelectedIndex].Panel;
            foreach (var section in sections)
                section.Panel.Visibility = section.Panel == selected ? Visibility.Visible : Visibility.Collapsed;
            if (IsLoaded) StartSectionEntranceAnimation(selected);
        };
        _selectWorkspaceSection = key =>
        {
            for (int index = 0; index < sections.Count; index++)
                if (sections[index].Key == key) { nav.SelectedIndex = index; break; }
        };
        Content = root;
        nav.SelectedIndex = 0;
        Unloaded += (_, _) => CancelSectionAnimation();
    }
}
