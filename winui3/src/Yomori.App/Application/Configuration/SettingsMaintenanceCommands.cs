using System;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Services;

namespace Yomori.UseCases.Configuration;

/// <summary>Explicit maintenance actions for the settings page; no window, binding or picker ownership.</summary>
internal static class SettingsMaintenanceCommands
{
    internal readonly record struct WatchdogSnapshot(bool Enabled, bool EnabledByDefault);
    internal readonly record struct LogModelSnapshot(bool Installed, bool Enabled, bool ErrorsEnabled, string DisplayName);
    internal readonly record struct ExternalLogFolder(string Path, string Label);

    internal enum MaintenanceAction { Watchdog, DiagnosticExport, ExternalLogPrune }
    private static readonly object BusyGate = new();
    private static readonly MaintenanceLease?[] Owners = new MaintenanceLease?[Enum.GetValues<MaintenanceAction>().Length];
    private static readonly long[] LatestRequests = new long[Owners.Length];
    private static long _nextRequest;
    internal static event Action<MaintenanceAction>? BusyChanged;

    internal sealed class MaintenanceLease : IDisposable
    {
        private int _released;
        internal MaintenanceLease(MaintenanceAction action, long request) { Action = action; Request = request; }
        internal MaintenanceAction Action { get; }
        internal long Request { get; }
        internal bool IsLatest { get { lock (BusyGate) return LatestRequests[(int)Action] == Request; } }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Release(this);
        }
    }

    internal static MaintenanceLease? TryBegin(MaintenanceAction action)
    {
        MaintenanceLease lease;
        lock (BusyGate)
        {
            if (Owners[(int)action] is not null) return null;
            var request = ++_nextRequest;
            LatestRequests[(int)action] = request;
            lease = new(action, request);
            Owners[(int)action] = lease;
        }
        PublishBusyChanged(action);
        return lease;
    }

    internal static bool IsBusy(MaintenanceAction action)
    {
        lock (BusyGate) return Owners[(int)action] is not null;
    }

    private static void RequireOwner(MaintenanceLease lease, MaintenanceAction action)
    {
        lock (BusyGate)
            if (lease.Action != action || !ReferenceEquals(Owners[(int)action], lease))
                throw new InvalidOperationException("设置维护操作已经失效。");
    }

    private static void Release(MaintenanceLease lease)
    {
        lock (BusyGate)
        {
            if (!ReferenceEquals(Owners[(int)lease.Action], lease)) return;
            Owners[(int)lease.Action] = null;
        }
        PublishBusyChanged(lease.Action);
    }

    private static void PublishBusyChanged(MaintenanceAction action)
    {
        var handlers = BusyChanged;
        if (handlers is null) return;
        foreach (Action<MaintenanceAction> handler in handlers.GetInvocationList())
        {
            try { handler(action); }
            catch (Exception error) { FailureLog.Write("settings.maintenance-busy-observer", error, level: FailureLog.Level.Warning); }
        }
    }

    internal static Task? WatchdogStartup => DiagnosticWatchdog.StartupTask;
    internal static WatchdogSnapshot ReadWatchdog() => new(DiagnosticWatchdog.IsEnabled, DiagnosticWatchdog.DefaultEnabled);
    internal static Task SetWatchdogEnabledAsync(MaintenanceLease lease, bool enabled, IntPtr window)
    {
        RequireOwner(lease, MaintenanceAction.Watchdog);
        return DiagnosticWatchdog.SetEnabledAsync(enabled, window);
    }

    internal static Task ExportDiagnosticAsync(MaintenanceLease lease, string destination)
    {
        RequireOwner(lease, MaintenanceAction.DiagnosticExport);
        // Capture the run before dispatching collection, exactly as the previous UI entry did.
        var run = DiagnosticRun.Current;
        var logDir = AppPaths.LogDir;
        var dataDir = RdpSessionService.AgentPayloadRoot;
        return Task.Run(() => DiagnosticBundle.ExportAsync(destination, logDir, dataDir, run?.Snapshot,
            run?.MarkerStatus ?? "未初始化"));
    }

    internal static LogModelSnapshot ReadLogModel()
    {
        var model = TaskLogModelPackage.Current;
        var installed = model is not null;
        return new(installed, installed && TaskLogModel.Enabled, installed && TaskLogModel.ErrorsEnabled,
            model?.DisplayName ?? string.Empty);
    }

    internal static async Task<string> ImportLogModelAsync(string explicitlyPickedArchive)
    {
        var model = await TaskLogModelPackage.ImportAsync(explicitlyPickedArchive).ConfigureAwait(false);
        return model.DisplayName;
    }

    internal static Task<ExternalLogUsage> ReadExternalLogUsageAsync(string correlation) =>
        Task.Run(() => ExternalLogStore.GetUsage(correlation));

    internal static Task<ExternalLogCleanupResult> PruneExternalLogsAsync(MaintenanceLease lease, int displayedKeepFiles, string correlation)
    {
        RequireOwner(lease, MaintenanceAction.ExternalLogPrune);
        return Task.Run(() => ExternalLogStore.Prune(displayedKeepFiles, correlation));
    }

    internal static ExternalLogFolder ReadPreferredExternalLogFolder()
    {
        var root = ExternalLogStore.PreferredRoot();
        return new(root.Path, root.Label);
    }
}
