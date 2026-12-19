using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class TasksPage
{
    private sealed record DispatchMode(string Id, string Label, string Prompt, int Port = 0, bool Companion = false)
    {
        public override string ToString() => Label;
    }

    private sealed record DispatchOption(string Id, string Name)
    {
        public override string ToString() => Name == Id ? Name : $"{Name} · {Id}";
    }

    private static readonly DispatchMode[] DispatchModes =
    {
        new("mfaa", "MFAAvalonia · 已勾选任务", "实例名称或 ID，留空用当前实例"),
        new("mxu", "MXU · 已勾选任务", "选择下方实例或输入已识别的 ID"),
        new("mfw", "MFW / FOS · 直接执行", "配置 ID，留空用当前配置"),
        new("bun", "Bunshin · 桌面分身", "配置名称或 ID"),
        new("oks", "OK · 指定一次性任务", "任务序号，从 1 开始"),
        new("baah", "BAAH · 执行已保存配置", "配置文件名（含 .json）"),
        new("man", "火影 · MaaPiCli", "", Companion: true),
        new("sraCli", "SRA · 专用 CLI", "配置名", Companion: true),
        new("maaCli", "MAA · 独立 maa-cli", "任务名", Companion: true),
        new("baas", "BAAS · baasx", "任务 ID，如 mail", Companion: true),
        new("asu", "ASU · 源码入口", "玩法", Companion: true),
        new("lalc", "LALC · Python 工作流", "工作流名称", Companion: true),
        new("nkasPy", "NIKKE · Python 入口", "实例名", Companion: true),
        new("azurPy", "AzurPilot · Python 入口", "实例名", Companion: true),
        new("nikke", "NIKKE · WebUI", "实例名", 12271),
        new("maa", "MAA · 远程控制轮询", "MAA 用户标识符", 18571),
        new("sra", "SRA · MCP", "配置名", 5073),
        new("zzz", "绝区零 · MCP", "独立应用 ID，留空执行一条龙", 23001),
        new("pilot", "AzurPilot · MCP 启动实例", "实例名称", 22268),
    };

    private static string[] DispatchCandidates(LaunchProject? project, string? frontend)
    {
        var id = project?.Id ?? "";
        if (frontend == "picli" && id != "man") return Array.Empty<string>();
        if (id is "maaash" or "maanikki" or "maayuan" or "maaqnzl" or "okgi" or "okkes" or "maadxcb3" or "mccframework") return Array.Empty<string>();
        var configured = project?.DispatchModes;
        if (configured is not { Count: > 0 })
            configured = LaunchPresetStore.Baseline.Projects.FirstOrDefault(p => p.Id == id)?.DispatchModes;
        if (configured is { Count: > 0 }) return configured.OrderByDescending(m => m == frontend).ToArray();
        return frontend is "mfaa" or "mxu" or "mfw" or "oks" ? new[] { frontend } : Array.Empty<string>();
    }

    private async Task<JsonElement> ProbeDispatchAsync(TaskConfig task, string request)
    {
        var channel = VM.Config.Rdp.Channels.FirstOrDefault(c => c.Id.Equals(task.ChannelId, StringComparison.OrdinalIgnoreCase));
        if (task.ChannelId.Length == 0)
            return await ScriptDispatch.InvokeAsync(request, true, 15, CancellationToken.None);
        if (channel is null || !VM.RdpSettings.Enabled) throw new InvalidOperationException("请先启用并连接目标通道。");
        var server = VM.FindExistingAgentServer(channel);
        if (server?.CurrentGeneration is not { } generation || server.Implementation != "rust" ||
            !Version.TryParse(server.AgentVersion, out var version) || version < new Version(3, 2, 13))
            throw new InvalidOperationException("请连接当前通道，确认目标账户的 Rust 代理已更新到 3.2.13 或以上。不会读取主控账户的配置。");
        var reply = await server.CallMcpAsync(generation, new McpCallFrame { Op = "script_probe", Text = request },
            TimeSpan.FromSeconds(18), CancellationToken.None);
        if (!server.IsCurrentGeneration(generation)) throw new InvalidOperationException("通道已重连，请重新识别。 ");
        if (!reply.Ok) throw new InvalidOperationException(reply.Error);
        return JsonSerializer.Deserialize<JsonElement>(reply.Data);
    }

    private bool SaveDispatch(TaskConfig task, string? next)
    {
        var previous = task.ExecutionBinding;
        task.ExecutionBinding = next;
        if (VM.SaveConfig()) return true;
        task.ExecutionBinding = previous;
        return false;
    }

    private async void OnConfigureDispatch(object sender, RoutedEventArgs e)
    {
        if (VM.SelectedTask is not { } task || !VM.CanEdit || !CommitPendingFormEdits()) return;
        try { await ConfigureDispatchAsync(task); }
        catch (Exception error) { FailureLog.Write("dispatch.configure", code: error.HResult); await DialogHelper.ShowMessageAsync("无法配置主动执行", error.Message); }
    }

    private async Task ConfigureDispatchAsync(TaskConfig task)
    {
        var path = task.ScriptPath;
        var channel = task.ChannelId;
        var source = task.ScriptProjectId ?? "";
        var previous = task.ExecutionBinding;
        bool Current() => CanSetScriptPath(task, channel) && ReferenceEquals(task, VM.SelectedTask) && task.ScriptPath == path
            && (task.ScriptProjectId ?? "") == source && task.ExecutionBinding == previous;
        var library = LaunchPresetStore.Library;
        var resolution = FindScriptProject(task, library) is { } known ? LaunchPresetResolver.ForProject(library, known, path)
            : channel.Length == 0 ? LaunchPresetStore.Resolve(path, library).Resolution : LaunchPresetResolver.Resolve(library, path, null);
        var project = resolution.ProjectId;
        var modes = DispatchCandidates(resolution.Project, resolution.Frontend?.Id)
            .Select(id => DispatchModes.FirstOrDefault(m => m.Id == id)).OfType<DispatchMode>().ToList();
        if ((modes.Count == 0 || !task.HasScriptPath) && previous is null)
        {
            await DialogHelper.ShowMessageAsync("需要可识别的执行入口", "请先选择脚本并绑定程序。此入口若已有专用启动参数，可直接用原参数列表。未确认主动执行能力的版本不会自动套用其他前端。 ");
            return;
        }
        JsonElement prior = default;
        try { if (previous != null) prior = JsonSerializer.Deserialize<JsonElement>(previous); } catch (JsonException ex) { FailureLog.Write("dispatch.read-binding", code: ex.HResult); }
        string Saved(string key) => prior.ValueKind == JsonValueKind.Object && prior.TryGetProperty(key, out var v) ? v.ToString() : "";
        var mode = new ComboBox { Header = "执行方式", ItemsSource = modes, HorizontalAlignment = HorizontalAlignment.Stretch };
        var entry = new TextBox { Header = "配套程序（留空自动查找）", PlaceholderText = "执行账户上的完整路径" };
        var read = new Button { Content = "重新识别并读取配置" };
        var select = new ComboBox { Header = "已发现的配置或任务", HorizontalAlignment = HorizontalAlignment.Stretch };
        var profile = new TextBox { MaxLength = 160 };
        var port = new TextBox { Header = "本机服务端口", MaxLength = 5 };
        var tool = new TextBox { Header = "单项工具 ID（留空运行实例）", MaxLength = 100 };
        var credential = new ToggleSwitch { Header = "使用执行账户的凭据保管库" };
        var credentialHelp = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var launch = new ToggleSwitch { Header = "服务未运行时打开脚本" };
        var launchHelp = new TextBlock { Text = "仅打开已绑定的程序，需预先配置服务并关闭启动自跑。关闭后仅等待现有服务。", TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var reuse = new ToggleSwitch { Header = "复用已打开的 MFW 实例" };
        var reuseHelp = new TextBlock { Text = "仅在支持复用的版本开启。只监控转发进程时，退出后将提示任务结果未确认。", FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var quit = new ToggleSwitch { Header = "完成后退出脚本" };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 12 };
        var preview = new Button { Content = "核对命令与执行目标" };
        var panel = new StackPanel { Spacing = 10, MinWidth = 320, MaxWidth = 440 };
        foreach (var control in new UIElement[] { mode, entry, read, select, profile, port, tool, credential, credentialHelp, launch, launchHelp, reuse, reuseHelp, quit, note, preview, status }) panel.Children.Add(control);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "主动执行 · " + task.DisplayName,
            Content = new ScrollViewer { Content = panel, MaxHeight = Math.Max(230, Math.Min(530, XamlRoot.Size.Height - 250)) },
            PrimaryButtonText = "应用", IsPrimaryButtonEnabled = false, CloseButtonText = "取消",
            SecondaryButtonText = previous is null ? "" : "恢复原启动设置" };
        var epoch = 0;
        string token = "", actual = "", fingerprint = "";
        string? draft = null;
        bool scanned = false, readOkList = false;
        void Invalidate(bool reset = false)
        {
            epoch++;
            draft = null;
            dialog.IsPrimaryButtonEnabled = false;
            if (reset) { scanned = false; token = actual = fingerprint = ""; select.ItemsSource = null; select.Visibility = Visibility.Collapsed; }
            preview.IsEnabled = scanned;
            status.Text = scanned ? fingerprint : "请读取目标账户中的脚本配置。";
        }
        static Visibility Show(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;
        void ChangeMode()
        {
            if (mode.SelectedItem is not DispatchMode m) return;
            bool restore = Saved("kind") == m.Id;
            entry.Visibility = Show(m.Companion);
            entry.Text = restore && m.Companion ? Saved("entry") : "";
            profile.Header = m.Prompt;
            profile.Visibility = Show(m.Prompt.Length > 0);
            profile.Text = restore ? Saved("profile") : m.Id == "oks" ? (project == "oknte" ? "2" : "1") : m.Id == "asu" ? "diver" : "";
            launch.Visibility = launchHelp.Visibility = port.Visibility = Show(m.Port > 0);
            credential.Visibility = credentialHelp.Visibility = Show(m.Port > 0 && m.Id != "maa");
            credential.IsOn = restore && Saved("credential") == "True";
            credentialHelp.Text = $"开启后读取 Windows 保管库中的 Yomori/{m.Id}/端口，用户名 local。关闭后不发送凭据。";
            launch.IsOn = restore && Saved("launch") == "True";
            port.Text = restore ? Saved("port") : m.Port.ToString();
            tool.Visibility = Show(m.Id is "maa" or "nikke" or "sra");
            tool.Header = m.Id == "maa" ? "MAA 任务类型" : m.Id == "sra" ? "单项任务名称或序号（留空执行整组）" : "单项工具 ID（留空运行实例）";
            tool.Text = restore ? Saved("task") : m.Id == "maa" ? "LinkStart" : "";
            reuse.Visibility = reuseHelp.Visibility = Show(m.Id == "mfw");
            reuse.IsOn = restore && Saved("reuse") == "True";
            quit.Visibility = Show(m.Id is "mxu" or "mfaa" or "bun" or "oks");
            quit.IsOn = restore ? Saved("quit") == "True" : quit.Visibility == Visibility.Visible;
            note.Text = m.Id switch
            {
                "maa" => "先在 MAA 配置取任务和回报端点 http://127.0.0.1:端口/maa/getTask 和 /maa/report。使用独立用户标识符并开启轮询。",
                "pilot" => "开启本机 MCP SSE。只确认实例启动，不等待日常完成。",
                "oks" => "退出开关只影响本次任务。请核对版本中的任务顺序，更新后重新识别。",
                "nkasPy" or "azurPy" => "该入口会启动常驻服务并运行实例。等待进程结束可能不会自动收尾，如服务已运行请改用服务接口。",
                "sraCli" => "使用 Core 或 Full 包的 SRA-cli.exe，执行后退出。",
                "maaCli" => "请选择独立的 maa-cli 程序及其任务配置。它与图形界面分开保存配置。",
                _ when m.Port > 0 => "请开启该账户的本机服务。仅连接所选安装目录中的进程，取消等待不会强停第三方服务。",
                _ when quit.Visibility == Visibility.Visible => "开启后仅本次执行结束时退出。请先在脚本内保存勾选的任务。",
                _ => "请先保存脚本配置，关闭脚本自身的启动自跑，避免重复执行。"
            };
            Invalidate(true);
        }
        async Task Scan(bool verify)
        {
            if (mode.SelectedItem is not DispatchMode m) return;
            Invalidate(!verify);
            int revision = epoch;
            status.Text = "正在读取执行账户中的配置…";
            try
            {
                var value = profile.Text.Trim();
                var service = m.Port > 0;
                var taskId = tool.Text.Trim();
                if (verify && m.Id == "maa" && value.Length == 0) throw new InvalidOperationException("请填写 MAA 用户标识符。");
                if (service && task.HasEnabledSubtasks) throw new InvalidOperationException("请先停用启动后子任务，避免和服务调用重复操作。 ");
                int.TryParse(port.Text, out int number);
                if (verify && service && number is < 1024 or > 65535) throw new InvalidOperationException("端口范围为 1024 到 65535。");
                var picked = select.SelectedItem is DispatchOption option && option.Id == value;
                string? resolvedName = null;
                string Encode(bool check, string summary) => JsonSerializer.Serialize(new { schema = 1, path, channel, source, project,
                    kind = m.Id, profile = value, task = taskId, port = number, quit = quit.IsOn, reuse = reuse.IsOn, launch = launch.IsOn, service, credential = credential.IsOn, resolvedName,
                    entry = m.Companion && actual.Length > 0 ? actual : entry.Text.Trim(), token, selected = picked && m.Id is not ("asu" or "maa") && (m.Id != "oks" || readOkList),
                    revision = library.Rev, preview = check, summary });
                var data = await ProbeDispatchAsync(task, Encode(verify, ""));
                if (revision != epoch || !Current()) return;
                actual = data.GetProperty("entry").GetString()!;
                var version = data.GetProperty("version").GetString();
                fingerprint = actual + (string.IsNullOrWhiteSpace(version) ? " · 版本未知，请核对前端" : " · " + version);
                if (data.GetProperty("autoRun").GetBoolean()) fingerprint += " · 检测到启动自跑，建议关闭以防重复。";
                if (!verify)
                {
                    token = data.GetProperty("token").GetString()!;
                    var choices = data.GetProperty("profiles").EnumerateArray().Select(i =>
                        new DispatchOption(i.GetProperty("id").GetString()!, i.GetProperty("name").GetString()!)).ToList();
                    readOkList = m.Id == "oks" && choices.Count > 0;
                    if (m.Id == "oks" && choices.Count == 0)
                    {
                        if (project == "oknte") choices.AddRange(new[] { new DispatchOption("1", "仅启动游戏"), new DispatchOption("2", "日常任务") });
                        else choices.Add(new("1", project == "okonmyoji" ? "任务调度" : "日常任务"));
                    }
                    if (m.Id == "asu") choices.AddRange(new[] { new DispatchOption("diver", "差分宇宙"), new DispatchOption("simul", "模拟宇宙") });
                    if (m.Id == "maa") foreach (var suffix in new[] { "", "-Combat", "-Recruiting", "-Base", "-Mall", "-Mission", "-WakeUp", "-AutoRoguelike" })
                        choices.Add(new("LinkStart" + suffix, "LinkStart" + suffix));
                    select.ItemsSource = choices;
                    select.Visibility = Show(choices.Count > 0);
                    var target = m.Id == "maa" ? taskId : value;
                    if (readOkList && Saved("kind") != "oks")
                    {
                        var daily = choices.FirstOrDefault(c => c.Name is "DailyRoutineTask" or "DailyTask" or "TaskScheduler");
                        if (daily != null) target = daily.Id;
                    }
                    select.SelectedItem = choices.FirstOrDefault(o => o.Id == target) ?? (target == "" && choices.Count == 1 ? choices[0] : null);
                    scanned = true;
                    preview.IsEnabled = true;
                    status.Text = fingerprint;
                    return;
                }
                if (data.TryGetProperty("resolvedName", out var resolved)) resolvedName = resolved.GetString();
                string summary = service ? $"{m.Label} · 127.0.0.1:{number} · {value} {taskId}" : actual + " " + data.GetProperty("arguments").GetString();
                draft = Encode(false, summary);
                status.Text = fingerprint + Environment.NewLine + summary;
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (Exception error) { FailureLog.Write("dispatch.probe", code: error.HResult); if (revision == epoch) status.Text = error.Message; }
        }
        entry.TextChanged += (_, _) => Invalidate(true);
        profile.TextChanged += (_, _) => Invalidate(mode.SelectedItem is DispatchMode { Id: "asu" } && scanned);
        port.TextChanged += (_, _) => Invalidate();
        tool.TextChanged += (_, _) => Invalidate();
        credential.Toggled += (_, _) => Invalidate();
        launch.Toggled += (_, _) => Invalidate();
        reuse.Toggled += (_, _) => Invalidate();
        quit.Toggled += (_, _) => Invalidate();
        select.SelectionChanged += (_, _) =>
        {
            if (select.SelectedItem is DispatchOption item)
            {
                if (mode.SelectedItem is DispatchMode { Id: "maa" }) tool.Text = item.Id;
                else profile.Text = item.Id;
            }
        };
        read.Click += async (_, _) => await Scan(false);
        preview.Click += async (_, _) => await Scan(true);
        mode.SelectionChanged += (_, _) => ChangeMode();
        mode.SelectedItem = modes.FirstOrDefault(m => m.Id == Saved("kind")) ?? modes.FirstOrDefault();
        if (modes.Count == 0) status.Text = "当前入口不再支持原配置，请恢复原启动设置。";
        dialog.Opened += async (_, _) => await Scan(false);
        dialog.Closed += (_, _) => epoch++;
        var result = await DialogHelper.ShowAsync(dialog);
        if (!Current() || result == ContentDialogResult.None || (result == ContentDialogResult.Primary && draft is null)) return;
        var next = result == ContentDialogResult.Primary ? draft : null;
        if (previous == next) return;
        if (!SaveDispatch(task, next)) throw new InvalidOperationException("保存失败，已恢复原执行方式。");
        RecordUndo("dispatch", _ => VM.Tasks.Contains(task) && task.ExecutionBinding == next && SaveDispatch(task, previous));
    }
}
