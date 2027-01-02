using System.IO;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private ScriptAdaptationProjection? _adaptations;
    internal ScriptAdaptationProjection Adaptations => _adaptations ??= new(_session, Report);
    partial void RefreshAdaptations() => Adaptations.Refresh();
    partial void DetachAdaptations() => _adaptations?.Dispose();
}

// Session notifications and activation run on the UI dispatcher. Only the Host owns
// scheduling, network preferences, HTTP, and the persistent adaptation cache.
internal sealed class ScriptAdaptationProjection(HostSession session, Action<string> report) : IDisposable
{
    private static readonly Lazy<byte[]> PublicKey = new(() =>
        ScriptAdaptationPackage.ReadPublicKey(typeof(ScriptAdaptationProjection).Assembly));
    private static readonly Version AppVersion = typeof(ScriptAdaptationProjection).Assembly.GetName().Version ?? new(0, 0, 0);
    private readonly CancellationTokenSource _stop = new();
    private ScriptAdaptationState? _state;
    private ScriptAdaptationAsset? _library, _icons;
    private IReadOnlyDictionary<string, byte[]>? _images;
    private Guid _epoch;
    private long _generation;
    private bool _admitting, _loading, _ready, _disposed;
    private string? _issue, _reported;

    internal event Action<string>? Changed;
    internal event Action<string>? LibraryChanged;
    internal event Action<string>? IconsChanged;
    internal byte[]? FindIcon(string id) => _images?.GetValueOrDefault(id);
    internal bool IsConfigured => _state?.Configured == true && PublicKey.Value.Length != 0;
    internal bool Checking => _admitting || _loading || IsConfigured && _state?.Checking == true;
    internal bool CanCheck => _ready && IsConfigured && !Checking;
    internal string LastResult => _state == null ? "请先接入支持脚本适配的后台。"
        : !IsConfigured ? "当前构建使用内置脚本适配。" : _issue ?? _state.Message;

    internal void Refresh()
    {
        if (_disposed) return;
        var view = session.Connected ? session.Current : null;
        var ready = view is { Maintenance: false, AutoExitBatch: null, ShutdownBatch: null } && !session.HasPending;
        var epoch = view?.Position.Epoch ?? Guid.Empty;
        var state = view?.Adaptations;
        if (_state == state && _epoch == epoch)
        {
            if (ready == _ready) return;
            _ready = ready;
            Notify(Changed);
            return;
        }
        _ready = ready;
        _epoch = epoch;
        _state = state;
        _issue = null;
        _loading = false;
        var generation = ++_generation;
        if (state != null && IsConfigured)
        {
            _ = ApplyAsync(state, epoch, generation);
            return;
        }
        if (state != null && (_library != null || _icons != null))
        {
            // An explicitly unconfigured build must never display a previous online projection.
            _library = _icons = null;
            _images = null;
            LaunchPresetStore.Activate(LaunchPresetStore.Baseline);
            Notify(LibraryChanged);
            Notify(IconsChanged);
        }
        Notify(Changed);
    }

    internal async Task CheckAsync()
    {
        if (_disposed || !CanCheck || session.Current?.Profile is not { } profile) return;
        var epoch = _epoch;
        _admitting = true;
        Notify(Changed);
        try
        {
            var reply = await session.SendForEpochAsync(new("adaptation-check", Version: profile.Version), epoch, _stop.Token);
            if (reply.Error != null) throw new InvalidOperationException(reply.Error.Message);
            Refresh(); // HostSession refreshes the snapshot on admission. Completion arrives through changes.
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.adaptations.request.1e0962f7", handledRoute: true);
            if (!_disposed && _epoch == epoch) Failed("request", error);
        }
        finally
        {
            _admitting = false;
            if (!_disposed) Notify(Changed);
        }
    }

    private bool Current(long generation) => !_disposed && generation == _generation && session.Connected &&
        session.Current?.Position.Epoch == _epoch && session.Current?.Adaptations == _state;

    private async Task ApplyAsync(ScriptAdaptationState state, Guid epoch, long generation)
    {
        _loading = true;
        Notify(Changed);
        try
        {
            if (state.Library is { } library && library != _library)
            {
                try
                {
                    var bytes = await ReadAsync("library", library, _library, epoch, generation);
                    var package = await Task.Run(() => ScriptAdaptationPackage.Read(bytes, PublicKey.Value,
                        AppVersion, LaunchPresetStore.Baseline), _stop.Token);
                    if (!Current(generation)) return;
                    if (package.PayloadHash != library.PayloadHash || package.Library.Rev != library.Revision ||
                        library.Revision <= LaunchPresetStore.Library.Rev) throw new InvalidDataException("脚本适配摘要或版本不匹配。");
                    LaunchPresetStore.Activate(package.Library);
                    _library = library;
                    Notify(LibraryChanged);
                    Notify(Changed);
                }
                catch (Exception error)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.adaptations.library.88e1e2d3", handledRoute: true);
                    if (Current(generation)) Failed("library", error);
                }
            }
            if (Current(generation) && state.Icons is { } icons && icons != _icons)
            {
                try
                {
                    var bytes = await ReadAsync("icons", icons, _icons, epoch, generation);
                    var package = await Task.Run(() => ScriptAdaptationIconPackage.Read(bytes, PublicKey.Value), _stop.Token);
                    if (!Current(generation)) return;
                    if (package.PayloadHash != icons.PayloadHash || package.Revision != icons.Revision)
                        throw new InvalidDataException("脚本图标摘要或版本不匹配。");
                    _images = package.Icons;
                    _icons = icons;
                    Notify(IconsChanged);
                }
                catch (Exception error)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.adaptations.icons.028e3794", handledRoute: true);
                    if (Current(generation)) Failed("icons", error);
                }
            }
        }
        finally
        {
            if (!_disposed && generation == _generation)
            {
                _loading = false;
                Notify(Changed);
                if (Current(generation) && !state.Checking && _issue == null && state.Message.Length != 0 && _reported != state.Correlation)
                {
                    _reported = state.Correlation;
                    Report(state.Message);
                }
            }
        }
    }

    private async Task<byte[]> ReadAsync(string target, ScriptAdaptationAsset asset, ScriptAdaptationAsset? previous,
        Guid epoch, long generation)
    {
        if (asset.Length is <= 0 or > ScriptAdaptationPackage.MaxBytes || asset.PayloadHash is not { Length: 64 } ||
            asset.Revision <= (previous?.Revision ?? 0)) throw new InvalidDataException("脚本适配大小、摘要或版本无效。");
        var bytes = new byte[asset.Length];
        for (var offset = 0; offset < bytes.Length; offset += ScriptAdaptationPart.ChunkBytes)
        {
            if (!Current(generation)) throw new OperationCanceledException();
            var reply = await session.SendForEpochAsync(new("adaptation-part", Target: target, Name: asset.PayloadHash,
                Offset: offset, Index: asset.Revision), epoch, _stop.Token);
            if (reply.Error != null || reply.AdaptationPart is not { } part || part.Target != target || part.Asset != asset ||
                part.Offset != offset || part.Data?.Length != Math.Min(ScriptAdaptationPart.ChunkBytes, bytes.Length - offset))
                throw new InvalidDataException("脚本适配分块无效。");
            part.Data.CopyTo(bytes, offset);
        }
        return bytes;
    }

    private void Failed(string stage, Exception error)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        FailureLog.Write("script-adaptation.projection-" + stage, error, id);
        _issue = $"脚本适配同步未完成，保留已加载的内容。诊断编号 {id}。";
        Report(_issue);
    }

    private void Report(string message)
    {
        try { report($"[脚本适配] {message}"); }
        catch (Exception error) { FailureLog.Write("script-adaptation.report", error, _state?.Correlation); }
    }

    private void Notify(Action<string>? handlers)
    {
        if (handlers == null) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try { handler(_state?.Correlation ?? ""); }
            catch (Exception error) { FailureLog.Write("script-adaptation.observer", error, _state?.Correlation); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ready = false;
        _generation++;
        Changed = LibraryChanged = IconsChanged = null;
        _stop.Cancel();
        _stop.Dispose();
    }
}
