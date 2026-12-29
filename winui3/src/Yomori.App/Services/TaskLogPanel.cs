using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
using Yomori.Models;

namespace Yomori.Services;

internal sealed class TaskLogPanel
{
    private static readonly Regex Markup = new(@"\[/?color(?::[^\]\r\n]*)?\]|<[^>\r\n]{1,300}>", RegexOptions.IgnoreCase);
    private static readonly Regex Technical = new(@"Traceback|\b(?:OCR|ONNX)\b|\.(?:cpp|hpp|dll|exe)\b|截图|截屏|窗口句柄|堆栈|点按元素战技|匹配到战斗脚本|正在检查画面|^Fetching:", RegexOptions.IgnoreCase);
    private static readonly Regex StackFrame = new(@"^\s*at\s+[\w.<>+`]+\(|^--- End of (?:inner exception )?stack trace", RegexOptions.CultureInvariant);
    private static readonly Regex ExceptionLine = new(@"^(?:(?:[A-Za-z_]\w*[.+])+)?(?:[A-Za-z_]\w*)?(?:Exception|Error)(?:\s*[:：]\s*(?<message>.*))?$", RegexOptions.CultureInvariant);
    private static readonly Regex Address = new(@"(?:https?|wss?)://\S+|[A-Za-z]:[\\/]\S+|(?:\d{1,3}\.){3}\d{1,3}", RegexOptions.IgnoreCase);
    private static readonly Regex Secret = new(@"密码|账号|用户名|口令|令牌|凭据|\b(?:password|token|secret|cookie|authorization)\b", RegexOptions.IgnoreCase);
    private static readonly Regex Human = new(@"[\p{IsCJKUnifiedIdeographs}]|[A-Za-z]{2,}\s+[A-Za-z]{2,}");
    private static readonly Regex EarlyEnd = new(@"(?<reason>[^,，。:：]{1,35}(?:不足|未解锁|已用尽|为\s*0))[,，。 ]+.{0,30}(?:结束|跳过)(?:本次|本轮|当前|本)?(?:任务|副本项)");
    private static readonly Regex Conditional = new(@"如果|假设|上次|历史|预计|否则|以免|^若");
    private static readonly Regex StepFailure = new(@"^(?:挑战失败|配置队伍失败)(?=$|[ :：,，。！!])");
    private static readonly Regex Recovery = new(@"恢复执行|补充.{0,12}后继续执行|^进入战斗$|^已结算\s*\d+\s*次|任务已成功完成");
    private static readonly Regex UnconfirmedEnd = new(@"^(?:任务结束|脚本执行结束|配置组.{0,120}执行结束)", RegexOptions.Compiled);
    private static readonly Regex BetterStart = new(@"^开始执行\s*(?<kind>JS\s*脚本|地图追踪任务)\s*[:：]\s*(?<name>.+)$");
    private static readonly Regex BetterEnd = new(@"^脚本执行结束\s*[:：]\s*(?<name>.+?)（[^（）]+）$");
    private static readonly Regex ScopeStart = new(@"^(?:任务开始|任务启动|开始执行|Starting (?:task|job|workflow)|Task started)\s*[:：]\s*", RegexOptions.IgnoreCase);
    private static readonly Regex ScopeSuccess = new(@"^(?:任务(?:已)?完成|(?:Task|Job|Workflow) completed)(?=$|[ :：,，。])", RegexOptions.IgnoreCase);
    private static readonly Regex ScopeFailure = new(@"^(?:任务(?:已)?失败|(?:Task|Job|Workflow) failed)(?=$|[ :：,，。])", RegexOptions.IgnoreCase);
    private static readonly Regex BetterOneDragon = new(
        @"^一条龙任务执行(?:\s*[:：]\s*|\s+)\d+\s*/", RegexOptions.Compiled);
    private static readonly Regex BetterConfigGroup = new(
        @"^配置组\s*[「""].+[」""]\s*加载完成，共\s*\d+\s*个脚本", RegexOptions.Compiled);
    private static readonly Regex TimePrefix = new(@"^\[?\d{2,4}(?:-\d\d-\d\d[ T])?:?\d\d:\d\d(?::\d\d)?(?:[.,]\d+)?\]?\s*(?:\|\s*)?(?:\[?(?:INF|INFO|WRN|WARN|WARNING|ERR|ERROR)\]?\s*(?:\|\s*)?)?", RegexOptions.IgnoreCase);
    private static readonly Regex LevelPrefix = new(@"^\[(?:INF|INFO|WRN|WARN|WARNING|ERR|ERROR)\]\s*", RegexOptions.IgnoreCase);
    private static readonly Regex Chinese = new(@"\p{IsCJKUnifiedIdeographs}");
    private static readonly Regex OkRecord = new(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d[,.]\d{3}\s+(?:INFO|WARNING|ERROR|CRITICAL)\s+(?<thread>\S+)\s+(?<sender>[\w.()-]+):\s*(?<message>.*)$", RegexOptions.Compiled);
    private static readonly Regex OkFile = new(@"^ok-script(?:\.\d{4}-\d\d-\d\d)?\.log$", RegexOptions.IgnoreCase);
    private static readonly Regex OkStepFailure = new(@"^任务失败标记\s*\|\s*(?<step>[^:：]+)\s*[:：]\s*(?:异常\s*[:：]\s*)?(?<reason>.+)$");
    private static readonly Regex OkDiagnostic = new(@"^(?:info_set\b|left_click\b|right_click\b|middle_click\b|send_key\b|Page\s|UI goto\b)", RegexOptions.IgnoreCase);
    private static readonly Regex GameEvidence = new(@"(?:\binfo_set\s+(?:current_stamina|back_up_stamina|stamina|sanity|trailblaze_power|battle_count)\s*[:=]?\s*\d|点击\s*[「『“][^」』”\r\n]{1,120}[」』”])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BareInput = new(@"^(?:(?:[A-Za-z_][\w.]*):\s*)?(?:send[_ ]?key\b|press(?:ed|ing)?\s+(?:key\b|\S+\s+key\b)|按下|按键|(?:left_click|right_click|middle_click|click|点击)\s*\(?-?\d+\s*[,，]\s*-?\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly Queue<string> _context = new();
    private readonly Func<TaskLogModelInput, Task<TaskLogModelJudgment?>> _classify;
    private string _contextTask = string.Empty;
    private string? _outerTask;
    private string _task = string.Empty;
    private string _stopReason = string.Empty;
    private string _failure = string.Empty;
    private string _betterName = string.Empty;
    private string _betterKind = string.Empty;
    private string _betterStartTime = string.Empty;
    private string _okTask = string.Empty;
    private string _okFailure = string.Empty;
    private string _docMode = string.Empty;
    private string? _docFile;
    private bool _okStream;

    private readonly string? _correlation;

    internal TaskLogPanel(Func<TaskLogModelInput, Task<TaskLogModelJudgment?>> classify, string? correlation = null)
    {
        _classify = classify;
        _correlation = correlation;
    }
    internal TaskLogPanel(Func<TaskLogModelInput, Task<int?>> classify, string? correlation = null)
        : this(async input =>
        {
            var label = await classify(input).ConfigureAwait(false);
            return label is null ? null : TaskLogModelJudgment.FromLabel(label.Value);
        }, correlation) { }
    internal TaskLogPanel(Func<string, string, string[], Task<int?>> classify)
        : this(input => classify(input.Task, input.Text, input.Context)) { }

    internal static bool CanConsiderGameEvidence(string raw) => !Secret.IsMatch(raw) && !Technical.IsMatch(raw) && GameEvidence.IsMatch(raw);

    public void Reset()
    {
        ResetRun();
        _docMode = string.Empty;
        _docFile = null;
    }

    private void ResetRun()
    {
        _context.Clear();
        _contextTask = string.Empty;
        _task = _stopReason = _failure = string.Empty;
        _betterName = _betterKind = _betterStartTime = string.Empty;
        _okTask = _okFailure = string.Empty;
        _okStream = false;
    }

    public Task<ExternalLogLine> Prepare(ExternalLogLine line, string? taskName, string? sourceFile = null)
    {
        if (!string.Equals(_outerTask, taskName, StringComparison.Ordinal))
        {
            ResetRun();
            if (sourceFile is null) _docMode = string.Empty;
            _outerTask = taskName;
        }
        if (sourceFile is not null && !string.Equals(_docFile, sourceFile, StringComparison.Ordinal))
        {
            _docFile = sourceFile;
            _docMode = string.Empty;
        }
        if (line.Text.Length == 0 || line.Kind is ExternalLogKind.Heartbeat or ExternalLogKind.Gap ||
            line.Level is ExternalLogLevel.Trace or ExternalLogLevel.Debug)
            return Task.FromResult(WithAnalysis(line, line.Text));
        // A dedicated adapter already resolved this node's deterministic meaning.
        // The model may complement unadapted rows, but it must not hide or rewrite one.
        if (line.Kind == ExternalLogKind.Node)
        {
            ObserveDocumentMode(Markup.Replace(line.Text, string.Empty).Trim(' ', '\t', '▶', '▸', '✔', '■', '⚠', '✗', '✘'));
            return Task.FromResult(WithAnalysis(line, line.Text));
        }

        var archive = line.ArchiveText;
        var ok = OkRecord.Match(line.Raw.Length > 0 ? line.Raw : line.Text);
        var isOk = !line.Compact && ok.Success && (_okStream || OkFile.IsMatch(Path.GetFileName(sourceFile) ?? string.Empty) ||
            ok.Groups["sender"].Value == "ok" && ok.Groups["message"].Value.StartsWith("ok-script", StringComparison.Ordinal) ||
            ok.Groups["thread"].Value == "TaskExecutor" && ok.Groups["sender"].Value == "TaskExecutor" &&
                ok.Groups["message"].Value.StartsWith("get queued onetime_task ", StringComparison.Ordinal));
        if (isOk && ProjectOkRecord(line, archive, ok) is { } projected)
            return Task.FromResult(projected);

        var text = Markup.Replace(isOk ? ok.Groups["message"].Value : line.Text, string.Empty)
            .Trim(' ', '\t', '▶', '▸', '✔', '■', '⚠', '✗', '✘').Trim();
        if (!line.Compact) text = LevelPrefix.Replace(TimePrefix.Replace(text, string.Empty), string.Empty);
        if (ExceptionLine.Match(text) is { Success: true } exception)
            text = exception.Groups["message"].Success ? exception.Groups["message"].Value.Trim() : string.Empty;
        ObserveDocumentMode(text);
        if (text.Length == 0 || text.StartsWith("关键字命中：", StringComparison.Ordinal) || Technical.IsMatch(text) ||
            StackFrame.IsMatch(text) || Secret.IsMatch(text) || BareInput.IsMatch(text))
            return Task.FromResult(line.KeywordHit ? WithAnalysis(line, line.Text) : Create(line, archive, string.Empty, line.Kind));

        // Adapter- and rule-owned failure/warning events are already final.
        // Keep the safety filters above, but let neither derived rules nor the model rewrite them.
        if (line.Kind is ExternalLogKind.TaskFail or ExternalLogKind.NodeFail or ExternalLogKind.Warn)
            return Task.FromResult(WithAnalysis(line, line.Text));

        if (line.Kind == ExternalLogKind.TaskStart)
        {
            if (text.StartsWith("一条龙任务执行", StringComparison.Ordinal))
                return Task.FromResult(Create(line, archive, text, ExternalLogKind.Notice));
            if (text == "停止运行")
            {
                ResetRun();
                return Task.FromResult(Create(line, archive, "■ 停止运行", ExternalLogKind.Notice));
            }
            ResetRun();
            _task = ScopeStart.Replace(text, string.Empty);
            if (BetterStart.Match(text) is { Success: true } start)
            {
                _betterName = start.Groups["name"].Value;
                _betterKind = start.Groups["kind"].Value.StartsWith("JS", StringComparison.Ordinal) ? "Javascript" : "Pathing";
                _betterStartTime = line.SourceTime;
                _task = _betterName;
            }
            if (!Secret.IsMatch(_task)) Remember(_task, ModelMessage(line, text, isOk));
            return Task.FromResult(Create(line, archive, "▶ " + text, line.Kind));
        }

        if (!isOk && ScopeFailure.IsMatch(text) && !Conditional.IsMatch(text))
        {
            ResetRun();
            return Task.FromResult(Create(line, archive, "✘ " + text, ExternalLogKind.TaskFail, text));
        }

        if (!isOk && !Conditional.IsMatch(text))
        {
            if (EarlyEnd.Match(text) is { Success: true } early)
                _stopReason = Regex.Replace(early.Groups["reason"].Value.Replace("挑战卷", "挑战券", StringComparison.Ordinal),
                    @"为\s*0$", "不足");
            else if (Recovery.IsMatch(text))
                _stopReason = _failure = string.Empty;
            if (StepFailure.IsMatch(text))
            {
                _failure = text;
                return Task.FromResult(Create(line, archive, "✘ " + text, ExternalLogKind.TaskFail, text));
            }
        }

        if (line.Kind == ExternalLogKind.TaskDone)
        {
            var result = _failure.Length > 0 ? Create(line, archive, $"✘ 任务失败：{CurrentTask(taskName)} · {_failure}", ExternalLogKind.TaskFail)
                : _stopReason.Length > 0 ? Create(line, archive, $"■ 任务提前结束：{CurrentTask(taskName)} · {_stopReason}", ExternalLogKind.Notice)
                : UnconfirmedEnd.IsMatch(text) ? Create(line, archive, "■ " + text, ExternalLogKind.Notice)
                : Create(line, archive, "✔ " + text, ExternalLogKind.TaskDone);
            var verified = sourceFile is not null && _stopReason.Length == 0 && _failure.Length == 0 && _betterName.Length > 0 &&
                BetterEnd.Match(text).Groups["name"].Value == _betterName
                ? ConfirmBetterEndAsync(line, archive, result, sourceFile, _betterName, _betterKind, _betterStartTime, _correlation)
                : Task.FromResult(result);
            ResetRun();
            return verified;
        }

        if (!Human.IsMatch(text) && !GameEvidence.IsMatch(text))
            return Task.FromResult(line.KeywordHit ? WithAnalysis(line, line.Text) : Create(line, archive, string.Empty, line.Kind));

        var name = CurrentTask(taskName);
        if (Secret.IsMatch(name)) name = string.Empty;
        var modelText = ModelMessage(line, text, isOk);
        if (!string.Equals(_contextTask, name, StringComparison.Ordinal)) _context.Clear();
        var context = _context.ToArray();
        Remember(name, modelText);
        // A MaaFramework focus message is authored by the task. Keep it when the
        // model abstains, after the same diagnostics and privacy filters above.
        var keepFocus = line.Kind == ExternalLogKind.Notice && line.Compact &&
            MaaEndGrammar.KernelLine.IsMatch(line.Raw) && ExternalLogGrammar.EventName.IsMatch(line.Raw);
        return ResolveAsync(line, archive, text, new TaskLogModelInput(Address.Replace(name, "<path>"), modelText, context,
            Focus: _task.Length > 0, DocMode: _docMode), keepFocus, isOk);
    }

    private void ObserveDocumentMode(string text)
    {
        if (BetterOneDragon.IsMatch(text))
            _docMode = "一条龙";
        else if (_docMode.Length == 0 &&
            (text.StartsWith("启用配置组任务的数量", StringComparison.Ordinal) || BetterConfigGroup.IsMatch(text)))
            _docMode = "配置组";
    }

    private void Remember(string task, string text)
    {
        _contextTask = task;
        if (_context.Count > 0 && _context.Last() == text) return;
        if (_context.Count == 4) _context.Dequeue();
        _context.Enqueue(text);
    }

    private static string ModelMessage(ExternalLogLine line, string body, bool isOk)
    {
        var raw = line.Raw.Length > 0 ? line.Raw : line.Text;
        if ((!line.Compact || line.ModelOnly || isOk) && TaskLogModelInputView.HasTransport(raw) && !Secret.IsMatch(raw))
            return Address.Replace(raw, "<path>");
        var safe = Address.Replace(body, "<path>");
        return line.Level switch
        {
            ExternalLogLevel.Trace => "<time> TRACE | " + safe,
            ExternalLogLevel.Debug => "<time> DEBUG | " + safe,
            ExternalLogLevel.Info => "<time> INFO | " + safe,
            ExternalLogLevel.Warn => "<time> WARN | " + safe,
            ExternalLogLevel.Error => "<time> ERROR | " + safe,
            _ => safe,
        };
    }

    private ExternalLogLine? ProjectOkRecord(ExternalLogLine line, string archive, Match record)
    {
        var thread = record.Groups["thread"].Value;
        var sender = record.Groups["sender"].Value;
        var message = record.Groups["message"].Value.Trim();
        _okStream = true;
        const string pickup = "get queued onetime_task ";
        if (thread == "TaskExecutor" && sender == "TaskExecutor" && message.StartsWith(pickup, StringComparison.Ordinal))
        {
            var name = CleanOkText(message[pickup.Length..]);
            if (name.Length == 0) return SuppressOkDiagnostic(line, archive);
            ResetRun();
            _okStream = true;
            _task = _okTask = name;
            return Create(line, archive, "▶ 任务开始：" + name, ExternalLogKind.TaskStart);
        }

        if (sender == "MainWindow" && message.StartsWith("Window closed", StringComparison.Ordinal))
        {
            ResetRun();
            _okStream = true;
        }
        if (GameEvidence.IsMatch(message) && !Secret.IsMatch(message) && !Technical.IsMatch(message)) return null;

        if (thread != "TaskExecutor" || sender is "ui_mixin" or "task_login_patch" || OkDiagnostic.IsMatch(message))
            return SuppressOkDiagnostic(line, archive);

        if (_okTask.Length == 0) return SuppressOkDiagnostic(line, archive);

        if (sender == "TaskExecutor")
        {
            var terminal = _okTask + " exception stopped";
            if (!message.Equals(terminal, StringComparison.Ordinal) && !message.StartsWith(terminal + " ", StringComparison.Ordinal))
                return SuppressOkDiagnostic(line, archive);

            var failure = "任务失败：" + _okTask + (_okFailure.Length == 0 ? string.Empty : " · " + _okFailure);
            ResetRun();
            _okStream = true;
            return Create(line, archive, "✘ " + failure, ExternalLogKind.TaskFail, failure);
        }

        if (sender != "DailyTask") return null;
        if (message.TrimEnd('!', '！', '。') == "日常完成" && _okTask == "一键日常")
        {
            var reason = _okFailure;
            ResetRun();
            _okStream = true;
            return reason.Length == 0
                ? Create(line, archive, "✔ 任务完成：一键日常", ExternalLogKind.TaskDone)
                : Create(line, archive, "■ 任务结束：一键日常 · " + reason, ExternalLogKind.Notice);
        }

        if (OkStepFailure.Match(message) is { Success: true } failed)
        {
            var step = CleanOkText(failed.Groups["step"].Value);
            var reason = CleanOkText(failed.Groups["reason"].Value);
            if (reason.Equals("Loop time out.", StringComparison.OrdinalIgnoreCase)) reason = "等待超时";
            if (step.Length == 0 || reason.Length == 0) return SuppressOkDiagnostic(line, archive);
            _okFailure = step + "：" + reason;
            return Create(line, archive, "⚠ " + _okFailure, ExternalLogKind.Warn);
        }

        if (message.StartsWith("开始任务:", StringComparison.Ordinal) || message.StartsWith("开始任务：", StringComparison.Ordinal))
        {
            var step = CleanOkText(message[5..]);
            return step.Length == 0 ? SuppressOkDiagnostic(line, archive) : Create(line, archive, "开始执行" + step, ExternalLogKind.Notice);
        }

        return message.StartsWith("开始执行日常任务", StringComparison.Ordinal) || message.StartsWith("开始第 1/1 轮任务执行", StringComparison.Ordinal)
            ? SuppressOkDiagnostic(line, archive) : null;
    }

    private static string CleanOkText(string text) => Secret.IsMatch(text) ? string.Empty :
        Address.Replace(Markup.Replace(text, string.Empty), "<path>").Trim();

    private static ExternalLogLine SuppressOkDiagnostic(ExternalLogLine line, string archive) =>
        line.KeywordHit ? WithAnalysis(line, line.Text) : Create(line, archive, string.Empty, line.Kind);

    internal static string? DescribeMaafwScreenshotLine(string message, LogLabelMap labels)
    {
        var kernel = MaaEndGrammar.KernelLine.Match(message);
        if (!kernel.Success || kernel.Groups["lvl"].Value is "DBG" or "TRC") return null;

        var body = kernel.Groups["rest"].Value;
        if (kernel.Groups["lvl"].Value == "ERR" &&
            body.StartsWith("failed to get target rect for wait_freezes", StringComparison.Ordinal))
            return "⚠ 等待界面稳定时，未能定位目标区域";

        var callback = ExternalLogGrammar.EventName.Match(body);
        if (!callback.Success) return null;

        var kind = callback.Groups[1].Value;
        if (kind.StartsWith("Tasker.Task.", StringComparison.Ordinal)) return null;
        var details = MaafwDetails.Parse(body);
        var focus = details.FocusFor(kind);
        if (focus.Length == 0 && kind is ("Node.PipelineNode.Starting" or "Node.PipelineNode.Failed"))
            focus = details.SingleFocus();
        var readable = CleanScreenshotText(focus, labels);
        if (readable is not null) return readable;

        if (kind is not ("Node.PipelineNode.Starting" or "Node.PipelineNode.Failed")) return null;
        var description = labels.ResolveNode(details.Node);
        if (description.Length == 0 && Chinese.IsMatch(details.Node)) description = details.Node;
        readable = CleanScreenshotText(description, labels);
        return readable is null ? null : (kind == "Node.PipelineNode.Failed" ? "⚠ 步骤失败：" : "▸ ") + readable;
    }

    private static string? CleanScreenshotText(string text, LogLabelMap labels)
    {
        if (text.StartsWith('$')) text = labels.ResolveI18n(text);
        text = Markup.Replace(LogTextSanitizer.Clean(text, labels), string.Empty).Trim();
        return Human.IsMatch(text) && !Secret.IsMatch(text) && !Technical.IsMatch(text)
            ? Address.Replace(text, "<path>") : null;
    }

    private string CurrentTask(string? name) => _task.Length > 0 ? _task : name ?? string.Empty;

    private static Task<ExternalLogLine> ConfirmBetterEndAsync(ExternalLogLine line, string archive, ExternalLogLine fallback,
        string sourceFile, string name, string kind, string startTime, string? correlation) => Task.Run(() =>
    {
        var stem = Path.GetFileNameWithoutExtension(sourceFile);
        const string prefix = "better-genshin-impact";
        if (!stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !DateOnly.TryParseExact(stem[prefix.Length..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            !TimeOnly.TryParseExact(startTime, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(line.SourceTime, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)) return fallback;
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(sourceFile)!, "ExecutionRecords", stem[prefix.Length..] + ".json");
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 4 * 1024 * 1024)
            {
                FailureLog.Write("task-log-panel.better-record-size", correlation: correlation, level: FailureLog.Level.Warning);
                return fallback;
            }
            using var records = JsonDocument.Parse(file);
            if (records.RootElement.ValueKind != JsonValueKind.Object ||
                !records.RootElement.TryGetProperty("execution_records", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                FailureLog.Write("task-log-panel.better-record-schema", correlation: correlation, level: FailureLog.Level.Warning);
                return fallback;
            }
            bool? success = null;
            foreach (var entry in items.EnumerateArray())
            {
                if (!entry.TryGetProperty("project_name", out var project) || project.GetString() != name ||
                    !entry.TryGetProperty("type", out var type) || type.GetString() != kind ||
                    !entry.TryGetProperty("start_time", out var from) || !from.TryGetDateTimeOffset(out var began) ||
                    !entry.TryGetProperty("end_time", out var to) || !to.TryGetDateTimeOffset(out var finished) || finished < began ||
                    DateOnly.FromDateTime(began.DateTime) != date || DateOnly.FromDateTime(finished.DateTime) != date ||
                    Math.Abs((TimeOnly.FromDateTime(began.DateTime) - start).TotalSeconds) >= 1.1 ||
                    Math.Abs((TimeOnly.FromDateTime(finished.DateTime) - end).TotalSeconds) >= 1.2 ||
                    !entry.TryGetProperty("is_successful", out var result) || result.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
                if (success.HasValue)
                {
                    FailureLog.Write("task-log-panel.better-record-ambiguous", correlation: correlation, level: FailureLog.Level.Warning);
                    return fallback;
                }
                success = result.GetBoolean();
            }
            return success switch
            {
                true => Create(line, archive, "✔ 任务完成：" + name, ExternalLogKind.TaskDone),
                false => Create(line, archive, "✘ 任务失败：" + name, ExternalLogKind.TaskFail, "任务失败：" + name),
                null => fallback,
            };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            FailureLog.Write("task-log-panel.better-record-unavailable", error, correlation, level: FailureLog.Level.Info);
            return fallback;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            FailureLog.Write("task-log-panel.better-record-read", error, correlation, level: FailureLog.Level.Warning);
            return fallback;
        }
    });

    private async Task<ExternalLogLine> ResolveAsync(ExternalLogLine original, string archive, string text,
        TaskLogModelInput input, bool keepFocus, bool isOk)
    {
        var judgment = await _classify(input).ConfigureAwait(false);
        var label = judgment?.Label;
        // Adapted node lines already carry deterministic step semantics. Only
        // unadapted/raw rows let a model boundary add a script or subtask marker.
        var boundary = original.Kind == ExternalLogKind.Node || isOk
            ? null
            : judgment?.VerifiedBoundary(input.Text ?? string.Empty);
        if (boundary is not null)
            return Boundary(original, archive, text, boundary);
        return label switch
        {
            null when original.ModelOnly => new ExternalLogLine { NodeText = archive, Raw = original.Raw, Level = original.Level,
                SourceTime = original.SourceTime, CanCaptureError = original.CanCaptureError, ErrorCaptureId = original.ErrorCaptureId },
            null => original,
            1 when !isOk && ScopeStart.IsMatch(text) => Create(original, archive, "▶ " + text, ExternalLogKind.TaskStart),
            2 => Create(original, archive, text, ExternalLogKind.Notice),
            3 when !isOk && ScopeSuccess.IsMatch(text) => Create(original, archive, "✔ " + text, ExternalLogKind.TaskDone),
            4 when !isOk && !Conditional.IsMatch(text) => Create(original, archive, "✘ " + text, ExternalLogKind.TaskFail, text),
            5 => Create(original, archive, "⚠ " + text, ExternalLogKind.Warn),
            _ when original.KeywordHit => WithAnalysis(original, original.Text),
            _ when keepFocus => Create(original, archive, text, ExternalLogKind.Notice),
            _ => Create(original, archive, string.Empty, original.Kind),
        };
    }

    private static ExternalLogLine Boundary(ExternalLogLine original, string archive, string text,
        TaskLogBoundaryResult boundary)
    {
        var script = boundary.Scope == TaskLogBoundaryScope.Script;
        if (boundary.Phase == TaskLogBoundaryPhase.Start)
            return Create(original, archive, (script ? "▶ " : "▸ ") + text,
                script ? ExternalLogKind.TaskStart : ExternalLogKind.Node, boundary: boundary);
        return boundary.Outcome switch
        {
            TaskLogBoundaryOutcome.Failure =>
                Create(original, archive, "✘ " + text,
                    script ? ExternalLogKind.TaskFail : ExternalLogKind.Node,
                    script ? text : null, boundary),
            TaskLogBoundaryOutcome.Exception =>
                Create(original, archive, "⚠ " + text,
                    script ? ExternalLogKind.Warn : ExternalLogKind.Node, boundary: boundary),
            _ => Create(original, archive, "✔ " + text,
                script ? ExternalLogKind.TaskDone : ExternalLogKind.Node, boundary: boundary),
        };
    }

    private static ExternalLogLine WithAnalysis(ExternalLogLine original, string text) => new()
    {
        Text = text, NodeText = original.NodeText, Raw = original.Raw, Level = original.Level,
        Kind = original.Kind, KeywordHit = original.KeywordHit, SourceTime = original.SourceTime,
        Compact = original.Compact, AnalysisComplete = true, CanCaptureError = original.CanCaptureError,
        ErrorCaptureId = original.ErrorCaptureId, ModelBoundary = original.ModelBoundary,
    };

    private static ExternalLogLine Create(ExternalLogLine original, string archive, string text, ExternalLogKind kind,
        string? error = null, TaskLogBoundaryResult? boundary = null) => new()
    {
        Text = text, NodeText = archive, Raw = original.Raw, Level = original.Level,
        Kind = kind, KeywordHit = original.KeywordHit, SourceTime = original.SourceTime, Compact = true,
        AnalysisComplete = true,
        ModelBoundary = boundary,
        AnalysisErrors = error is null ? Array.Empty<AnalyzedTaskError>() :
            new[] { new AnalyzedTaskError(Address.Replace(error, "<path>"),
                ExternalLogFilter.SourceTimestamp(original.Raw.Length > 0 ? original.Raw : original.Text) is { Length: > 0 } source
                    ? source : original.SourceTime) },
        CanCaptureError = original.CanCaptureError, ErrorCaptureId = original.ErrorCaptureId,
    };
}

/// <summary>Keep the original ordering when GPU requests complete asynchronously.</summary>
internal sealed class TaskLogQueue<T>
{
    private readonly Queue<(T Value, ExternalLogLine Original, Task<ExternalLogLine> Output, string? Correlation)> _pending = new();
    private readonly FailureLog.RepeatedFailure _analysisFailure = new("task-log-queue.analysis-failed");

    public void Add(T value, ExternalLogLine original, Task<ExternalLogLine> output, string? correlation = null) =>
        _pending.Enqueue((value, original, output, correlation));

    public void Drain(Action<T, ExternalLogLine> emit, bool final = false)
    {
        var waiting = 0;
        var canceled = 0;
        string? waitingId = null;
        string? canceledId = null;
        while (_pending.TryPeek(out var item))
        {
            var status = item.Output.Status;
            var unfinished = status is not (TaskStatus.RanToCompletion or TaskStatus.Canceled or TaskStatus.Faulted);
            if (unfinished && !final && _pending.Count <= 256) break;
            _pending.Dequeue();
            if (status == TaskStatus.Faulted)
            {
                _analysisFailure.Report(item.Output.Exception!, item.Correlation);
            }
            else if (status == TaskStatus.Canceled)
            {
                if (canceled++ == 0) canceledId = item.Correlation;
            }
            else if (unfinished)
            {
                if (waiting++ == 0) waitingId = item.Correlation;
                ObserveReleased(item.Output, item.Correlation);
            }
            else
            {
                _analysisFailure.End(recovered: true);
            }
            var output = status == TaskStatus.RanToCompletion ? item.Output.Result : item.Original;
            if (output.AnalysisModelIdentity.Length != 0 &&
                !TaskLogModel.IsCurrentAnalysis(output.AnalysisModelIdentity, output.AnalysisModelGeneration)) output = item.Original;
            if (output.ModelOnly) output = new ExternalLogLine { NodeText = output.ArchiveText, Raw = output.Raw,
                Level = output.Level, SourceTime = output.SourceTime, CanCaptureError = output.CanCaptureError, ErrorCaptureId = output.ErrorCaptureId };
            output.DisplayOverride = item.Original.DisplayOverride;
            if (final)
            {
                output.CanCaptureError = false;
                output.ErrorCaptureId = string.Empty;
            }
            emit(item.Value, output);
        }
        if (waiting > 0)
            FailureLog.Write(final ? "task-log-queue.final-pending-analysis" : "task-log-queue.backlog-fallback",
                correlation: waitingId, observations: waiting, level: final ? FailureLog.Level.Info : FailureLog.Level.Warning);
        if (canceled > 0)
            FailureLog.Write("task-log-queue.analysis-canceled", correlation: canceledId,
                observations: canceled, level: FailureLog.Level.Info);
    }

    public void Clear()
    {
        while (_pending.TryDequeue(out var item))
        {
            if (!item.Output.IsCompletedSuccessfully && !item.Output.IsCanceled)
                ObserveReleased(item.Output, item.Correlation);
        }
        _analysisFailure.End(recovered: false);
    }

    private static void ObserveReleased(Task<ExternalLogLine> output, string? correlation)
    {
        _ = output.ContinueWith(task => FailureLog.Write("task-log-queue.released-analysis-failed", task.Exception, correlation),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
