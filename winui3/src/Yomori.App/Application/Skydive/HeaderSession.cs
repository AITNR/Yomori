using Yomori.Domain.Skydive;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Skydive;

// Owner-thread operations. The header is a lease on this coordinator, not a second session.
internal sealed partial class CodexSessionCoordinator
{
    internal int HeaderGeneration { get; private set; }
    internal CodexWindow? HeaderTarget { get; private set; }
    internal SkydiveConfig? HeaderConfig { get; private set; }
    internal SkyRunControl? HeaderControl { get; private set; }
    internal bool HeaderStopping { get; private set; }

    internal int? TryBeginHeader(CodexWindow window, SkydiveConfig config, bool external, bool otherWork)
    {
        if (HeaderOwns || HeaderStopping || Busy || Blocked || Preview != null || InputUncertain ||
            !config.Enabled || window.Controlled && !config.ControlEnabled || !window.Target.Current ||
            (external || !window.Controlled) && (otherWork || window.ReferenceExpired) ||
            external && (!config.ExternalEnabled || !window.Controlled || window.Monitor)) return null;
        HeaderTarget = window;
        HeaderConfig = config;
        return ++HeaderGeneration;
    }

    internal bool HeaderCurrent(CodexWindow window, SkydiveConfig config, bool manualLock, bool totalLock) =>
        !HeaderStopping && ReferenceEquals(window, HeaderTarget) && ReferenceEquals(config, HeaderConfig) &&
        ControlPolicy.CanContinue(config.Enabled, window.Controlled, config.ControlEnabled, manualLock, totalLock) &&
        window.Target.Current;

    internal SkyRunControl AttachControl(int generation, SkyRunControl control)
    {
        if (generation != HeaderGeneration || !HeaderOwns || HeaderStopping || HeaderControl != null ||
            !ReferenceEquals(Preview, HeaderTarget)) throw SkyReceipt.Invalid();
        return HeaderControl = control;
    }

    internal int BeginHeaderStop()
    {
        HeaderStopping = true;
        int generation = ++HeaderGeneration;
        var control = HeaderControl;
        HeaderControl = null;
        control?.Disconnect();
        return generation;
    }

    internal bool FinishHeader(int generation)
    {
        if (generation != HeaderGeneration) return false;
        var control = HeaderControl;
        HeaderControl = null;
        HeaderTarget = null;
        HeaderConfig = null;
        HeaderStopping = false;
        control?.Disconnect();
        return true;
    }
}
