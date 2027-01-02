using System.ComponentModel;
using Yomori.Contracts;

namespace Yomori.ViewModels;

/// <summary>One stable binding source for the original window and all its pages.</summary>
internal sealed partial class HostPageModels : INotifyPropertyChanged
{
    private readonly HostSession _session;
    private Snapshot? Current => _session.Current;
    private bool _detached;

    internal HostPageModels(HostSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        RefreshPages();
        _session.Changed += RefreshPages;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal string FrontendMessage { get; private set; } = "";

    private void Notify(string name)
    {
        if (!_detached) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private void Report(string message) => ShowMessage(message);

    internal void ShowMessage(string message)
    {
        if (_detached || FrontendMessage == message) return;
        FrontendMessage = message;
        Notify(nameof(FrontendMessage));
    }

    internal void DetachSession()
    {
        _detached = true;
        _session.Changed -= RefreshPages;
        DetachAdaptations();
        PropertyChanged = null;
    }

    // HostSession publishes on the dispatcher. Keep the same objects across reconnects.
    private void RefreshPages()
    {
        if (_detached) return;
        RefreshShell();
        RefreshTasks();
        RefreshChannels();
        RefreshSettings();
        RefreshGraphics();
        RefreshHistory();
        RefreshSky();
        RefreshAdaptations();
    }

    partial void RefreshShell();
    partial void RefreshTasks();
    partial void RefreshChannels();
    partial void RefreshSettings();
    partial void RefreshGraphics();
    partial void RefreshHistory();
    partial void RefreshSky();
    partial void RefreshAdaptations();
    partial void DetachAdaptations();
}
