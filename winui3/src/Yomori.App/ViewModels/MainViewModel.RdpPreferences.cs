using System.ComponentModel;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal enum RdpBackendSettingKey
    {
        Render,
        Decode,
    }

    internal readonly record struct RdpBackendSnapshot(
        string Render, long RenderRevision, string Decode, long DecodeRevision);

    internal readonly record struct SetRdpBackendCommand(
        RdpBackendSettingKey Key, string Requested, long ExpectedRevision, string RequestId);

    internal readonly record struct SetRdpBackendResult(string Actual, long Revision, bool Saved);

    private readonly object _rdpBackendGate = new();
    private long _renderBackendRevision;
    private long _decodeBackendRevision;
    private bool _rdpBackendWatching;

    internal RdpBackendSnapshot RdpBackendSettings
    {
        get
        {
            lock (_rdpBackendGate)
            {
                if (!_rdpBackendWatching)
                {
                    _rdpBackendWatching = true;
                    Config.Rdp.PropertyChanged += OnRdpBackendPropertyChanged;
                }
                return new(Config.Rdp.RenderBackend, _renderBackendRevision,
                    Config.Rdp.DecodeBackend, _decodeBackendRevision);
            }
        }
    }

    private void OnRdpBackendPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, Config.Rdp)) return;
        lock (_rdpBackendGate)
        {
            switch (e.PropertyName)
            {
                case nameof(RdpConfig.RenderBackend):
                    _renderBackendRevision++;
                    break;
                case nameof(RdpConfig.DecodeBackend):
                    _decodeBackendRevision++;
                    break;
                default:
                    return;
            }
        }
        Post(() => OnPropertyChanged(nameof(RdpBackendSettings)));
    }

    private bool IsRdpBackendChoice(RdpBackendSettingKey key, string requested) => key switch
    {
        RdpBackendSettingKey.Render => RenderBackends.Items.Any(item => item.Key == requested),
        RdpBackendSettingKey.Decode => DecodeBackends.Items.Any(item => item.Key == requested),
        _ => false,
    };

    private static (string Value, long Revision) ReadRdpBackend(RdpBackendSnapshot snapshot, RdpBackendSettingKey key) =>
        key == RdpBackendSettingKey.Render ? (snapshot.Render, snapshot.RenderRevision)
            : (snapshot.Decode, snapshot.DecodeRevision);

    private void WriteRdpBackend(RdpBackendSettingKey key, string value)
    {
        switch (key)
        {
            case RdpBackendSettingKey.Render:
                Config.Rdp.RenderBackend = value;
                break;
            case RdpBackendSettingKey.Decode:
                Config.Rdp.DecodeBackend = value;
                break;
        }
    }

    internal SetRdpBackendResult SetRdpBackend(SetRdpBackendCommand command)
    {
        if (!Enum.IsDefined(command.Key)) return new("", 0, false);
        var (actual, revision) = ReadRdpBackend(RdpBackendSettings, command.Key);
        if (string.IsNullOrWhiteSpace(command.RequestId) || !IsRdpBackendChoice(command.Key, command.Requested) ||
            !_dispatcher.HasThreadAccess || command.ExpectedRevision != revision)
            return new(actual, revision, false);
        if (actual == command.Requested) return new(actual, revision, true);

        // Save changes to the existing next-connection preference only; never recreate a surface here.
        var operation = command.Key == RdpBackendSettingKey.Render ? "settings.rdp-render-backend" : "settings.rdp-decode-backend";
        var saved = TrySaveEdit(operation, command.RequestId,
            () => WriteRdpBackend(command.Key, command.Requested),
            () => WriteRdpBackend(command.Key, actual));
        // Report the actual retained state, including if rollback itself failed.
        var (retained, currentRevision) = ReadRdpBackend(RdpBackendSettings, command.Key);
        return new(retained, currentRevision, saved);
    }
}
