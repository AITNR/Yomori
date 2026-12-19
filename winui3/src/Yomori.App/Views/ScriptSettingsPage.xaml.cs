using System;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Yomori.Views;

// This page owns only Yomori task fallback settings; it never edits script-owned files.
public sealed partial class ScriptSettingsPage : Page
{
    private bool _loaded;
    private bool _syncing;

    public ScriptSettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        App.ViewModel.Tasks.CollectionChanged += OnTasksChanged;
        App.ViewModel.PropertyChanged += OnVmChanged;
        RefreshKeywordTasks();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        _loaded = false;
        App.ViewModel.Tasks.CollectionChanged -= OnTasksChanged;
        App.ViewModel.PropertyChanged -= OnVmChanged;
        SetKeywordTask(null);
    }

    private void OnTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (DispatcherQueue.HasThreadAccess) Refresh();
        else if (!DispatcherQueue.TryEnqueue(Refresh))
            Services.FailureLog.Write("script-settings.keyword-tasks-dispatch-rejected", localOnly: true);
        void Refresh() { if (_loaded) RefreshKeywordTasks(); }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "CanEdit" or "CanEditScripts" or "IsRunning")) return;
        if (DispatcherQueue.HasThreadAccess) Refresh();
        else if (!DispatcherQueue.TryEnqueue(Refresh))
            Services.FailureLog.Write("script-settings.keyword-editability-dispatch-rejected", localOnly: true);
        void Refresh() { if (_loaded) SyncKeywordControls(); }
    }

    private void Sync(Action action)
    {
        var previous = _syncing;
        _syncing = true;
        try { action(); }
        finally { _syncing = previous; }
    }

    private static ComboBoxItem Choice(object item, string label) =>
        new() { Tag = item, Content = label, HorizontalContentAlignment = HorizontalAlignment.Stretch };
}
