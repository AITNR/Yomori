namespace Yomori;

/// <summary>在加载旧配置、安装崩溃处理器和启动 XAML 前完成参数校验及工作区恢复。</summary>
internal static class StartupRouting
{
    internal static bool TryParseWorkspace(string[] args, out Guid workspace, out string? run)
    {
        workspace = default;
        run = null;
        if (args is not ["--host-workspace", _, ..] || args.Length is not (2 or 4) ||
            !Guid.TryParse(args[1], out workspace) || workspace == Guid.Empty) return false;
        if (args.Length == 2) return true;
        if (args[2] != "--show-run" || args[3].Length != 32 ||
            !Guid.TryParseExact(args[3], "N", out var id) || id == Guid.Empty) return false;
        run = id.ToString("N");
        return true;
    }

    internal enum Answer { Cancel, Yes, No }

    // 启动恢复只允许本次打开。即使用户选择了已有工作区，也不替换损坏或暂时不可读的记录。
    internal static bool TryResolveDefault(Func<Guid> getOrCreate, Func<IReadOnlyList<Guid>> list,
        Func<string, Answer> ask, out Guid workspace)
    {
        workspace = default;
        string? failure = null;
        while (true)
        {
            var action = failure == null ? Answer.Yes : ask(failure +
                "\n\n是：重试读取默认工作区。\n否：选择已有工作区，仅本次打开。\n取消：退出。");
            if (action == Answer.Cancel) return false;
            if (action == Answer.Yes)
            {
                try
                {
                    workspace = getOrCreate();
                    if (workspace != Guid.Empty) return true;
                    failure = "默认工作区编号无效。";
                }
                catch (Exception error)
                {
                    failure = error switch
                    {
                        InvalidDataException => "默认工作区记录损坏，已保留原文件。",
                        TimeoutException => "另一进程正在处理默认工作区，请稍后重试。",
                        UnauthorizedAccessException => "工作区路径不可用或访问权限不足。",
                        _ => "无法读取或保存默认工作区编号，请检查目录权限和可用空间。"
                    };
                }
                continue;
            }

            IReadOnlyList<Guid> ids;
            try { ids = list(); }
            catch (Exception)
            {
                failure = "无法列出已有工作区，请检查工作区目录和访问权限。";
                continue;
            }
            failure = "没有可选的已有工作区。";
            for (var i = 0; i < ids.Count; i++)
            {
                if (ids[i] == Guid.Empty) continue;
                var next = i + 1 < ids.Count ? "查看下一个" : "返回";
                var choice = ask($"已有工作区（{i + 1}/{ids.Count}）\n{ids[i]:N}\n\n" +
                    $"是：仅本次打开，不更改默认工作区。\n否：{next}。\n取消：退出。");
                if (choice == Answer.Cancel) return false;
                if (choice == Answer.Yes)
                {
                    workspace = ids[i];
                    return true;
                }
                failure = "未选择工作区，默认记录未更改。";
            }
        }
    }

    internal static bool IsLegacyAgent(string[] args)
    {
        const string bridge = "--bridge:";
        if (args.Length is not (1 or 2)) return false;
        var agent = Array.FindIndex(args, a => a.Equals("--rdp-agent", StringComparison.OrdinalIgnoreCase));
        if (agent < 0 || args.Length == 1) return agent >= 0;
        var option = args[1 - agent];
        return option.StartsWith(bridge, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(option[bridge.Length..]);
    }

    private static bool IsValue(string value) =>
        !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal);

    internal static bool IsRdpHost(string[] args)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (!seen.Add(key)) return false;
            if (key.Equals("--capture", StringComparison.OrdinalIgnoreCase)) continue;
            if (++i == args.Length || !IsValue(args[i])) return false;
            var value = args[i];
            switch (key.ToLowerInvariant())
            {
                case "--rdp-host" when value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0:
                case "--pipe":
                case "--owner" when long.TryParse(value, out var owner) && owner != 0:
                case "--parent-pid" when int.TryParse(value, out var pid) && pid > 0:
                    break;
                case "--geom":
                    if (value.Split(',') is not [var x, var y, var width, var height] ||
                        !int.TryParse(x, out _) || !int.TryParse(y, out _) ||
                        !int.TryParse(width, out var w) || w <= 0 || !int.TryParse(height, out var h) || h <= 0)
                        return false;
                    break;
                default:
                    return false;
            }
        }
        return seen.Contains("--rdp-host");
    }

    internal static bool IsGraphicsProbe(string[] args)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (!seen.Add(key)) return false;
            if (key == "--embed-vm")
            {
                if (i + 3 >= args.Length || !IsValue(args[i + 1]) || !IsValue(args[i + 2]) || !IsValue(args[i + 3]))
                    return false;
                i += 3;
                continue;
            }
            // 与各自的读取端保持相同的大小写规则，AVC420 开关由原生桥读取。
            if (key is "--embed-nokeys" or "--embed-nod3d" or "--embed-no-avc444-direct" or "--direct-gpu-no-present" ||
                key.Equals("--embed-avc420-only", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("--mstscax-inproc", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("--enable-direct-gpu", StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return args.Length != 0 && (!seen.Contains("--embed-nokeys") || seen.Contains("--embed-vm"));
    }
}
