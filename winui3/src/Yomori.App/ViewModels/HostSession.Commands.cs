using System.IO;
using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostSession
{
    private static bool ReadOnly(string method) => method is
        "health" or "snapshot" or "changes" or "operation" or "diagnostics" or "preflight" or "calendar-rule" or
        "history" or "history-folder" or "legacy-stats" or "notices" or "totals" or "activity" or "stats-page" or "script-lines" or
        "adaptation-part" or "shots" or "shot-part" or "scripts" or "catalog" or "preview-import" or "preview-removal" or "read-arguments" or
        "read-task-paths" or "task-editor" or "channels-inspect" or "sky-profiles" or "sky-progress";

    private static bool Journaled(Command c) => c.Method switch
    {
        "manual-input" => c.Gesture?.Kind is not ("claim" or "claim-relative" or "track" or "release" or "relative"),
        "control.live" or "repair-agent" or "channel-apply" or "surface-prepare" or "surface-connect" or "open-desktop" or
        "complete-wizard" or "profile" or "configure-channel" or "channel-target" or "remove-channel" or
        "copy-slot" or "copy-task" or "edit-wait" or "append-wait" or "toggle-entry" or "save-child" or "save-replay" or
        "delete-child" or "move-child" or "timeout" or "replace-monitor-keep" or "replace-monitor" or "wait-mode" or
        "wait-keep-game" or "task-stall" or "task-game" or "remove-watchdog" or "task-picture" or "task-paths" or
        "task-log" or "task-edit" or "arguments" or "rest-day" or "reset-rule" or "append-entry" or "move-entry" or
        "remove-entry" or "toggle-queue" or "queue-finish" or "undo" or "archive-task" or "delete-task" or "delete-slot" or
        "import-calendar" or "retime-slot" or "move-slot" or "create-entry" or "save-task" or "save-slot" or "automatic" or
        "settings" or "read-notice" or "start" or "update-download" or "update-check" or "package-inspect" or
        "package-check" or "package-install" => true,
        _ => false
    };

    private static bool SessionOnly(string method) => method is
        "adaptation-check" or
        "acknowledge-interruption" or "resume" or "cancel-auto-exit" or "stop" or "stop-script" or "pause-run" or
        "resume-run" or "cancel-shutdown" or "revoke-mcp" or "limit-mcp" or "package-cancel" or
        "inspect-agent" or "channel-prompt" or "wizard-status" or "wizard-cancel" or "surface-invite" or "decline-invite" or
        "surface-prompt" or "desktop-prompt" or "dismiss-desktop" or "surface-mount" or "surface-renew" or
        "surface-unmount" or "surface-released" or "surface-close" or "surface-observe" or "surface-mute" or "manual-input" or
        "release-manual" or "findings" or "release-findings" or "preview-replay" or "grant-replay" or "grant-arguments" or
        "sky-review" or "sky-inspect" or "sky-live-instruction" or "sky-live-open" or "sky-live-prepare" or
        "mirror-credential-prompt" or "mirror-credential" or "settings-directory" or "settings-credential-prompt" or
        "settings-credential" or "settings-export" or "settings-import" or "settings-usage";

    private static bool RefreshAfter(string method) => method is
        "adaptation-check" or
        "acknowledge-interruption" or "resume" or "cancel-auto-exit" or "stop" or "stop-script" or "pause-run" or
        "resume-run" or "cancel-shutdown" or "revoke-mcp" or "limit-mcp" or "package-cancel" or "surface-close" or
        "surface-observe" or "surface-mute" or "channel-apply" or "settings-import" or "grant-arguments";

    private static bool DuringRecovery(Command command) => command.Method is "wizard-status" or "wizard-cancel" or
        "acknowledge-interruption" or "cancel-auto-exit" or "cancel-shutdown" or "stop" or "stop-script" or
        "revoke-mcp" or "release-manual" or "release-findings" or "surface-unmount" or "surface-released" or
        "surface-close" or "dismiss-desktop" or "decline-invite" or "package-cancel" ||
        command is { Method: "sky-review" or "grant-replay", Enabled: false } or
            { Method: "settings-usage", Target: "proxy-recovery" };

    internal Task<Reply> QueryAsync(Command command, CancellationToken ct = default)
    {
        if (!ReadOnly(command.Method) || command.MirrorCredential != null || command.Gesture != null || command.LiveControl != null)
            throw new InvalidOperationException("只读查询不能提交操作或授权。");
        return SendAsync(command, ct);
    }

    internal Task<Reply> SendAsync(Command command, CancellationToken ct = default) =>
        SendForEpochAsync(command, RequireOnline().Position.Epoch, ct);

    private Snapshot RequireOnline()
    {
        var state = _state;
        if (!state.Online || state.View == null || _lifetime.IsCancellationRequested)
            throw new InvalidOperationException("请先重新接入后台。");
        return state.View;
    }

    internal Task<Reply> SendForEpochAsync(Command command, Guid epoch, CancellationToken ct = default)
    {
        if (RequireOnline().Position.Epoch != epoch) throw new InvalidOperationException("后台已更换，请重新确认。");
        return SerializedAsync(async token =>
        {
            var view = RequireOnline();
            if (view.Position.Epoch != epoch) throw new InvalidOperationException("后台已更换，请重新确认。");
            Validate(command, view);
            if (command.Method == "operation") return await QueryOperationAsync(command.Operation, epoch, token);
            if (ReadOnly(command.Method)) return await ExchangeAsync(command, epoch, token);
            var durable = Journaled(command);
            if (durable)
            {
                var pending = new Pending(command.Operation, epoch, false);
                Endpoint.Journal.Save(pending);
                _pending = pending;
            }
            var reply = await ExchangeAsync(command, epoch, token);
            try
            {
                if (durable && reply.Error == null)
                {
                    _pending = new(command.Operation, epoch, true);
                    Endpoint.Journal.Save(_pending);
                }
                else if (durable && reply.Error?.MayHaveApplied == false) ClearPending();
                if (reply.Error == null && command.Method == "acknowledge-interruption" && command.Operation == _pending?.Operation)
                    ClearPending();
                if (reply.Error?.MayHaveApplied == true && !durable)
                    Offline("操作结果待核实，请先检查实际状态并重新确认，勿重复提交。");
                if (Connected && (durable || RefreshAfter(command.Method))) await RefreshCoreAsync(token, epoch);
            }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested && Connected)
                    FailureLog.Write("host-session.post-command", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                Offline(Explain(error));
                throw;
            }
            return reply;
        }, ct);
    }

    private void Validate(Command c, Snapshot view)
    {
        bool write = Journaled(c);
        if (!ReadOnly(c.Method) && !write && !SessionOnly(c.Method))
            throw new InvalidOperationException("此操作不能直接提交，请使用对应的操作入口。");
        if (c.Offset < 0 || c.MirrorCredential != null && c.Method is not ("mirror-credential" or "settings-credential") ||
            c.Gesture != null && c.Method != "manual-input" || c.LiveControl != null && c.Method != "control.live" ||
            !TaskEditorWire.ValidEnvelope(c) || c.ChannelAction != null && c.Method is not ("channel-prompt" or "channel-apply"))
            throw new InvalidOperationException("请求字段与操作不匹配。");
        if ((write || c.Method is "operation" or "acknowledge-interruption" or "manual-input") != (c.Operation != Guid.Empty))
            throw new InvalidOperationException("请核对操作编号。");
        if (HasPending && !ReadOnly(c.Method) && !DuringRecovery(c))
            throw new InvalidOperationException("请先查询并核实原操作。");
        if (c.Method == "acknowledge-interruption" && (view.Unresolved != c.Operation || c.Enabled != true))
            throw new InvalidOperationException("中断记录已经改变，请重新核实。");
        if (c.Method is "channel-prompt" or "channel-apply" &&
            (c.ChannelAction == null || (c.Method == "channel-apply") != (c.Instance != Guid.Empty) ||
             c.Version != view.Profile?.Version || c.Revision != view.Revision))
            throw new InvalidOperationException("通道操作缺少确认或配置已变化。");
        if (c.Method == "cancel-shutdown" && (string.IsNullOrWhiteSpace(c.Target) || c.Target != view.ShutdownBatch || c.Channel != null))
            throw new InvalidOperationException("关机计划已改变，请重新核对批次。");
        if (c.Method is "stop" or "stop-script" or "pause-run" or "resume-run")
        {
            var run = view.Active;
            if (run == null || c.Target != run.Batch || c.Channel != null && run.Channel != c.Channel &&
                run.Channels?.Any(channel => channel.Channel == c.Channel) != true)
                throw new InvalidOperationException("目标批次或通道已经改变，请重新核对。");
        }
        if (c.Method == "cancel-auto-exit" && (c.Target == null || c.Target != view.AutoExitBatch))
            throw new InvalidOperationException("自动退出批次已改变。");
        if (c.Method == "settings")
        {
            if (c.Revision != view.Settings.Revision) throw new InvalidOperationException("通知设置已改变，请保留草稿并重新核对。");
            return;
        }
        if ((write && c.Method is not ("read-notice" or "manual-input" or "control.live") ||
            c.Method is "preflight" or "surface-prompt" or "desktop-prompt" or "mirror-credential" or "mirror-credential-prompt") &&
            c.Revision != view.Revision) throw new InvalidOperationException("日历已改变，请保留草稿并重新核对。");
        if ((c.Version != null || c.ExpectedDay != null || c.Method is "profile" or "complete-wizard" or "configure-channel" or
            "channel-target" or "remove-channel" or "create-entry" or "preflight" or "start" or "repair-agent" or
            "surface-prompt" or "surface-prepare" or "surface-connect" or "mirror-credential-prompt" or "mirror-credential" or
            "update-download" or "update-check" or "package-inspect" or "package-check" or "package-install") &&
            c.Version != view.Profile?.Version) throw new InvalidOperationException("配置已改变，请保留草稿并重新确认。");
        // Preflight and start use the calendar day as Scope. Edits of today's effective rule
        // carry both the displayed day and that rule's original scope. Never rebase a draft.
        if (c.Method is "preflight" or "start" && (view.TodayKey == null || c.Scope != view.TodayKey ||
                string.IsNullOrEmpty(c.Target) || c.Name is not ("daily" or "weekly") && !view.Today.Any(slot => slot.Id == c.Target)) ||
            c.ExpectedDay != null && (c.ExpectedDay != view.TodayKey || c.Scope != view.TodayScope))
            throw new InvalidOperationException("今日日期、规则或时段已改变，请重新核对。");
    }

    private async Task<Reply> ExchangeAsync(Command command, Guid epoch, CancellationToken token)
    {
        try
        {
            var result = await Endpoint.SendAsync(command, epoch, token);
            token.ThrowIfCancellationRequested();
            if (result.Position.Epoch != epoch || result.Error?.Code == "resync")
                throw new InvalidDataException("后台已更换或游标失效，请重新核对状态。");
            Closing(result);
            return result;
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && Connected)
                FailureLog.Write("host-session.exchange", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Offline(Explain(error));
            throw;
        }
    }
}
