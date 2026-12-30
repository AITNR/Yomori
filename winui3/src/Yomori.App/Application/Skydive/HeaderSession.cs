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
            !SkyWindowChoices.MayStart(window, config, external, otherWork)) return null;
        HeaderTarget = window;
        HeaderConfig = config;
        return ++HeaderGeneration;
    }

    internal bool HeaderCurrent(CodexWindow window, SkydiveConfig config, bool manualLock, bool totalLock) =>
        !HeaderStopping && ReferenceEquals(window, HeaderTarget) && ReferenceEquals(config, HeaderConfig) &&
        ControlPolicy.CanContinue(config.Enabled, window.Controlled, config.ControlEnabled, manualLock, totalLock) &&
        window.Target.Current;

    internal async Task<(CodexAccount Owner, SkyRunControl Control)> PrepareHeaderAsync(int generation,
        CodexWindow window, SkydiveConfig config, bool console, Action validate, Func<bool> locked,
        Func<Task<SkyAudioInput?>> device, Func<CodexFrame, CancellationToken, Task> show, CancellationToken ct)
    {
        validate();
        if (SkyWindowChoices.Restriction(window, locked()) is string reason) throw new CodexFailure(reason, CodexIssue.Target);
        SkydiveEngine.Validate(config.RealtimeModel, config.ReasoningEffort);
        var owner = await RequireWorkspaceAsync(ct);
        validate();
        var selected = await device();
        validate();
        await PreviewAsync(window, validate, show, ct, desktopControl: console && window.Monitor, localConsole: console);
        validate();
        if (!CanDrive) throw new CodexFailure(InputUncertain ? FreeRdpChannelInput.UncertainMessage :
            "请确认目标在前台且使用同构建代理。", CodexIssue.Target);
        return (owner, AttachControl(generation, new SkyRunControl(selected?.Id)
            { LineInput = selected?.Line == true, LocalConsole = console }));
    }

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
