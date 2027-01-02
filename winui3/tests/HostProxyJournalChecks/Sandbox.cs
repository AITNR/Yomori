using System.Text.Json.Nodes;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows
{
    // Link the three production proxy partials. Only supply the surrounding Host seams here.
    // Workspace.cs contributes the real handle identity checks. Never construct a Workspace.
    public sealed partial class WorkspaceConfiguration
    {
        private readonly Guid _id;
        private readonly SandboxManager _manager;
        private SandboxValue _value = null!;
        private string Version = "";
        internal bool InterruptOnReload { get; set; }

        internal WorkspaceConfiguration(Guid id, string path)
        {
            _id = id;
            _manager = new(path);
            RecoverProxyOnOpen();
            Reload();
        }

        private LegacyQueueSource Capture() => LegacyQueueSource.Capture(_manager.ConfigPath);
        private void Reload()
        {
            if (InterruptOnReload) throw new InterruptedReset();
            _value = _manager.LoadExisting();
            Version = Capture().Digest!;
        }

        private FileStream PinCurrent() => File.Open(_manager.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        internal bool PublishAddress(ProxyApproval approval, string address) =>
            PublishProxy(new ProxyAddress(new Uri(address), "", ""), "fixture", approval);

        // Stop between durable steps. A nonempty desired proof cannot match the
        // missing-only store, so a published config must take the actual rollback path.
        internal ProxySettingsJournal StageInterruptedEdit(string stage, string address)
        {
            var approval = PrepareProxyEdit(Guid.NewGuid());
            var previous = Capture();
            var edit = ProxyEdit(previous, address);
            var next = new LegacyQueueSource(previous.Path,
                ReplaceProxyToken(previous.Bytes!, edit.Offset, edit.Old.Length, edit.New));
            var id = StageProxy(stage, next.Bytes!);
            var journal = new ProxySettingsJournal(1, _id, approval.Ticket, "", id, previous.Digest!, next.Digest!,
                edit.Offset, edit.New.Length, edit.Old, approval.Key, 0, "", new string('A', 64));
            journal.Publish(ProxyMarker);
            return journal;
        }
    }

    internal sealed class InterruptedReset : Exception { }
    internal sealed record SandboxValue(string UpdateProxyUrl);
    internal sealed record SandboxManager(string ConfigPath)
    {
        internal SandboxValue LoadExisting() => new(LegacyQueueSource.Capture(ConfigPath)
            .ParseObject()["update_proxy_url"]!.GetValue<string>());
    }

    internal static class WorkspacePackages
    {
        internal sealed record Entry(string Path);
        internal static IEnumerable<Entry> Installed(Workspace workspace, LaunchPresetStore.Project project) =>
            throw new NotSupportedException();
    }
}

namespace Yomori.Services
{
    // No platform credential calls or fallback. Count attempted writes even if recovery catches them.
    internal enum CredentialReadStatus { Missing, Found }
    internal static class RdpCredentialStore
    {
        internal static int Mutations { get; private set; }
        internal static (CredentialReadStatus, string, string) ReadStampedSecret(string target, string ticket,
            out long written, out string? stamp)
        {
            written = 0;
            stamp = null;
            return (CredentialReadStatus.Missing, "", "");
        }
        private static bool Forbidden() { Mutations++; throw new InvalidOperationException(); }
        internal static bool WriteStampedSecret(string target, string user, string value, string correlation,
            string stamp) => Forbidden();
        internal static bool DeleteSecret(string target, string correlation, bool requireExisting) => Forbidden();
    }

    internal static class ChannelRemovalFiles
    {
        internal static FileStream LockSettings(string path) => new(path + ".write.lock", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        internal static bool Pending(string path) => false;
    }
    internal static class LegacyQueueRetirement
    {
        internal static bool HasLegacy(JsonObject root) => root.ContainsKey("tasks") || root.ContainsKey("rdp") ||
            root.ContainsKey("auto_start_tasks");
    }
    internal static class UpdateService
    {
        internal sealed class HostNetwork { internal void Revoke() => throw new NotSupportedException(); }
    }
    internal static class FailureLog
    {
        internal static void Write(string name, bool localOnly) { }
        internal static void Configure(string root, string logs) => throw new NotSupportedException();
    }
    internal static class ScriptSetup
    {
        internal static string Digest(string path) => throw new NotSupportedException();
        internal static bool LocalPath(string path) => throw new NotSupportedException();
    }
    internal static class LaunchPresetStore
    {
        internal sealed record Project(string Id);
        internal static class Library { internal static Project[] Projects => throw new NotSupportedException(); }
    }
}

namespace Yomori.Models
{
    // Required only for the unrelated task helpers in LegacyQueueSource and TaskTypeModels.
    public sealed record TaskConfig(string TaskKind, bool Enabled, string ScriptPath, string WaitTiming,
        int WaitSeconds, int Order, string PostTaskAction);
    public sealed class SubtaskConfig { }
}
