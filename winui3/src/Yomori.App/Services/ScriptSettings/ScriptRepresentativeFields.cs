using System.Globalization;

namespace Yomori.Services;

internal static class ScriptRepresentativeFields
{
    private sealed record Rule(string Group, string Label, ScriptSettingKind Kind, string? Note = null,
        ScriptSettingChoice[]? Choices = null, int? Min = null, int? Max = null, string? Parent = null,
        string? ParentValue = null, bool Plan = false);

    private const string General = "应用与外观", Game = "游戏连接", Training = "每日实训", Rewards = "领取奖励";
    private const string Power = "开拓力与副本", Echo = "历战余响", Events = "活动任务", Advanced = "运行与画面";

    private static ScriptSettingChoice[] Values(params (string Value, string Label)[] values) =>
        values.Select(v => new ScriptSettingChoice(v.Value, v.Label)).ToArray();

    private static Rule Toggle(string group, string label, string? note = null, bool plan = false, string? parent = null) =>
        new(group, label, ScriptSettingKind.Boolean, note, Parent: parent, ParentValue: "true", Plan: plan);
    private static Rule Number(string group, string label, int min, int max, bool plan = false, string? parent = null) =>
        new(group, label, ScriptSettingKind.Integer, Min: min, Max: max, Parent: parent, ParentValue: "true", Plan: plan);
    private static Rule List(string group, string label, ScriptSettingChoice[] values, bool plan = false, string? parent = null) =>
        new(group, label, ScriptSettingKind.Text, Choices: values, Parent: parent, ParentValue: "true", Plan: plan);

    // Locate only persisted keys in the native desktop registry and config template. Leave PY values,
    // OS hooks and independent account credentials under control of the original program.
    private static readonly IReadOnlyDictionary<string, Rule> March7 = new Dictionary<string, Rule>(StringComparer.Ordinal)
    {
        ["ui_language"] = List(General, "界面语言", Values(("auto", "自动"), ("zh_CN", "简体中文"), ("zh_TW", "繁體中文"),
            ("ja_JP", "日本語"), ("ko_KR", "한국어"), ("en_US", "English"))),
        ["close_window_action"] = List(General, "关闭窗口时", Values(("ask", "询问"), ("minimize", "最小化至托盘"), ("close", "关闭程序"))),
        ["overview_show_mascot"] = Toggle(General, "显示问候区 Q 版小人"),
        ["check_update"] = Toggle(General, "检查更新"),
        ["log_level"] = List(General, "日志级别", Values(("INFO", "普通"), ("DEBUG", "详细调试"))),
        ["log_overlay_enable"] = Toggle(General, "在游戏窗口显示实时日志"),
        ["play_audio"] = Toggle(General, "任务结束后播放提示音"),
        ["pause_after_success"] = Toggle(General, "成功后暂停"),
        ["exit_after_failure"] = Toggle(General, "失败后退出"),
        ["exit_app_after_success"] = Toggle(General, "任务全部成功后关闭助手"),
        ["game_launch_method"] = List(Game, "游戏启动方式", Values(("direct", "直接启动"), ("epic", "Epic"))),
        ["update_via_launcher"] = Toggle(Game, "通过启动器更新游戏"),
        ["update_game_timeout"] = Number(Game, "更新游戏超时（小时）", 1, 24, parent: "update_via_launcher"),
        ["auto_set_game_path_enable"] = Toggle(Game, "自动配置游戏路径"),
        ["refresh_hour"] = Number(Game, "游戏刷新时刻（时）", 0, 23),
        ["local_control_mode"] = List(Game, "Windows 本地操作模式", Values(("foreground", "前台"), ("background", "后台"))),
        ["use_background_screenshot"] = Toggle(Game, "优先使用后台截图"),
        ["game_optimization_enable"] = Toggle(Advanced, "启用游戏优化"),
        ["auto_lower_graphics_enable"] = Toggle(Advanced, "任务期间自动降低画质", parent: "game_optimization_enable"),
        ["auto_battle_detect_enable"] = Toggle(Advanced, "自动战斗和二倍速检测"),
        ["ocr_gpu_acceleration"] = List(Advanced, "OCR 加速方式", Values(("auto", "自动"), ("gpu", "GPU"), ("onnx_dml", "DirectML"),
            ("cpu", "CPU"), ("openvino_cpu", "OpenVINO CPU"), ("onnx_cpu", "ONNX Runtime CPU"))),
        ["autoplot_remember_enable"] = Toggle(Advanced, "记住自动对话开关"),
        ["autoplot_skip_enable"] = Toggle(Advanced, "有跳过按钮时自动跳过"),
        ["autoplot_click_enable"] = Toggle(Advanced, "自动选择对话选项"),
        ["autoplot_battle_detect_enable"] = Toggle(Advanced, "自动对话时检测自动战斗"),
        ["power_enable"] = Toggle(Power, "启用清体力", plan: true),
        ["power_plan_keep"] = Toggle(Power, "执行后保留体力计划", plan: true, parent: "power_enable"),
        ["power_plan_continue"] = Toggle(Power, "完成计划后刷默认副本", plan: true, parent: "power_enable"),
        ["instance_type"] = List(Power, "副本类型", Values(("拟造花萼（金）", "拟造花萼（金）"), ("拟造花萼（赤）", "拟造花萼（赤）"),
            ("凝滞虚影", "凝滞虚影"), ("侵蚀隧洞", "侵蚀隧洞"), ("饰品提取", "饰品提取")), plan: true, parent: "power_enable"),
        ["use_reserved_trailblaze_power"] = Toggle(Power, "允许使用后备开拓力", plan: true, parent: "power_enable"),
        ["use_fuel"] = Toggle(Power, "允许使用燃料", plan: true, parent: "power_enable"),
        ["tp_before_instance"] = Toggle(Power, "进副本前传送至锚点", plan: true, parent: "power_enable"),
        ["instance_team_enable"] = Toggle(Power, "副本开始时切换队伍", plan: true, parent: "power_enable"),
        ["instance_team_number"] = new(Power, "切换至队伍编号", ScriptSettingKind.Text, Plan: true,
            Parent: "instance_team_enable", ParentValue: "true"),
        ["build_target_enable"] = Toggle(Power, "启用培养目标", plan: true),
        ["build_target_scheme"] = List(Power, "培养目标识别方案", Values(("instance", "按副本"), ("drop", "按素材")), true, "build_target_enable"),
        ["build_target_ornament_weekly_count"] = Number(Power, "每周饰品提取次数", 0, 7, true, "build_target_enable"),
        ["echo_of_war_enable"] = Toggle(Echo, "启用历战余响", plan: true),
        ["echo_of_war_start_day_of_week"] = Number(Echo, "每周开始日（1 为周一）", 1, 7, true, "echo_of_war_enable"),
        ["daily_enable"] = Toggle(Training, "执行每日实训", plan: true),
        ["daily_material_enable"] = Toggle(Training, "使用合成材料完成实训", plan: true, parent: "daily_enable"),
        ["daily_memory_one_enable"] = Toggle(Training, "使用回忆一完成实训", plan: true, parent: "daily_enable"),
        ["reward_enable"] = Toggle(Rewards, "启用奖励领取", plan: true),
        ["reward_dispatch_enable"] = Toggle(Rewards, "领取委托奖励", plan: true, parent: "reward_enable"),
        ["reward_mail_enable"] = Toggle(Rewards, "领取邮件奖励", plan: true, parent: "reward_enable"),
        ["reward_assist_enable"] = Toggle(Rewards, "领取支援奖励", plan: true, parent: "reward_enable"),
        ["reward_quest_enable"] = Toggle(Rewards, "领取每日实训奖励", plan: true, parent: "reward_enable"),
        ["reward_srpass_enable"] = Toggle(Rewards, "领取无名勋礼奖励", plan: true, parent: "reward_enable"),
        ["reward_achievement_enable"] = Toggle(Rewards, "领取成就奖励", plan: true, parent: "reward_enable"),
        ["reward_redemption_code_enable"] = Toggle(Rewards, "领取兑换码奖励", plan: true, parent: "reward_enable"),
        ["activity_enable"] = Toggle(Events, "启用活动检测", plan: true),
        ["activity_dailycheckin_enable"] = Toggle(Events, "每日签到", plan: true, parent: "activity_enable"),
        ["activity_gardenofplenty_enable"] = Toggle(Events, "花藏繁生", plan: true, parent: "activity_enable"),
        ["activity_realmofthestrange_enable"] = Toggle(Events, "异器盈界", plan: true, parent: "activity_enable"),
        ["activity_planarfissure_enable"] = Toggle(Events, "位面分裂", plan: true, parent: "activity_enable"),
    };

    private static readonly Dictionary<string, string> OkApNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Basic Options"] = "基础设置", ["AutoPickupTask"] = "自动采集", ["AutoCombatTask"] = "自动战斗",
        ["AutoSprintTask"] = "快速奔跑", ["DailyTask"] = "一键日常", ["HomeDailyTask"] = "家园每日",
        ["CommissionDailyTask"] = "委托每日", ["ClaimDailyTask"] = "每日收菜", ["SuperQueueTask"] = "超级队列",
        ["SkipDialogTask"] = "跳过对话", ["AutoFlashDefenseTask"] = "闪光闪避/弹反",
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, Rule>> OkApRules =
        new Dictionary<string, IReadOnlyDictionary<string, Rule>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Basic Options"] = new Dictionary<string, Rule>(StringComparer.Ordinal)
            {
                ["Exit App when Game Exits"] = Toggle(Game, "游戏退出时关闭助手"),
                ["Auto Resize Game Window"] = Toggle(Game, "自动调整游戏窗口"),
                ["Mute Game while in Background"] = Toggle(Game, "游戏在后台时静音"),
                ["Launch with DX11"] = Toggle(Game, "通过 DX11 启动"),
                ["Minimize Window to System Tray when Closing"] = Toggle(General, "关闭窗口时最小化到托盘"),
            },
            ["AutoPickupTask"] = new Dictionary<string, Rule>(StringComparer.Ordinal)
            {
                ["拾取"] = Toggle("自动采集", "拾取物品"), ["挖矿"] = Toggle("自动采集", "挖矿"), ["砍树"] = Toggle("自动采集", "伐木"),
            },
            ["AutoCombatTask"] = new Dictionary<string, Rule>(StringComparer.Ordinal)
            {
                ["启用倒计时检测"] = Toggle("自动战斗", "启用倒计时检测"),
                ["按 E/R 强制进入战斗"] = Toggle("自动战斗", "按 E 或 R 强制进入自动战斗", "开启后按技能键可能接管战斗操作。"),
                ["红条灵敏度 (%)"] = Number("自动战斗", "入战红条灵敏度（%）", 50, 200),
                ["红条填充要求 (%)"] = Number("自动战斗", "入战红条横贯要求（%）", 10, 100),
                ["脱战红条灵敏度 (%)"] = Number("自动战斗", "脱战红条灵敏度（%）", 30, 200),
                ["脱战红条填充要求 (%)"] = Number("自动战斗", "脱战红条横贯要求（%）", 30, 100),
            },
            ["AutoSprintTask"] = new Dictionary<string, Rule>(StringComparer.Ordinal)
            {
                ["快速奔跑角色数量"] = Number("快速奔跑", "参与冲刺的角色数", 1, 3),
                ["Shift 连按间隔 (ms)"] = Number("快速奔跑", "连续冲刺间隔（毫秒）", 50, 10000),
                ["冲刺间隔 (ms)"] = Number("快速奔跑", "连续冲刺间隔（旧版，毫秒）", 50, 10000),
                ["切换角色间隔 (ms)"] = Number("快速奔跑", "切换角色间隔（毫秒）", 300, 10000),
                ["切人后首次冲刺延迟 (ms)"] = Number("快速奔跑", "切人后首次冲刺延迟（毫秒）", 50, 2000),
                ["长按 Shift 时关闭自动战斗"] = Toggle("快速奔跑", "长按 Shift 时关闭自动战斗"),
            },
            ["DailyTask"] = new Dictionary<string, Rule>(StringComparer.Ordinal)
            {
                ["家园每日"] = Toggle("一键日常", "执行家园每日"),
                ["委托每日"] = Toggle("一键日常", "执行委托每日", "需要解锁自动战斗，执行时会消耗体力。"),
                ["每日收菜"] = Toggle("一键日常", "领取每日奖励"),
                ["生成汇总文件"] = Toggle("一键日常", "生成汇总文件"),
                ["自动打开汇总文件"] = Toggle("一键日常", "自动打开汇总文件", parent: "生成汇总文件"),
            },
        };

    internal static bool TryOkApTitle(string file, out string title)
    {
        if (OkApNames.TryGetValue(file, out var documented)) { title = documented; return true; }
        title = file;
        return file.Length is > 4 and <= 80 && file.EndsWith("Task", StringComparison.Ordinal)
            && file.All(char.IsAsciiLetterOrDigit) && !file.Contains("Account", StringComparison.OrdinalIgnoreCase)
            && !file.Contains("Login", StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<ScriptSettingField> Project(string project, string relative, IReadOnlyList<ScriptSettingField> fields)
    {
        var name = Path.GetFileNameWithoutExtension(relative);
        if (project == ScriptRepresentativeLocations.March7)
            return name is ("config" or "plan") ? Apply(fields, March7, planOnly: name == "plan", allowOtherTaskFields: false) : [];
        if (project == ScriptRepresentativeLocations.OkAp)
        {
            if (!TryOkApTitle(name, out var title)) return []; // Do not edit launcher/account state even if a user browses to it.
            var projected = OkApRules.TryGetValue(name, out var rules)
                ? Apply(fields, rules, planOnly: false, allowOtherTaskFields: name != "Basic Options", otherGroup: title)
                : fields.Where(SafeOkAp).Select(f => f with { Group = title }).ToArray();
            return projected.Select(f => f.Path.Length == 1 && f.Kind == ScriptSettingKind.Boolean
                ? f.Path[0] switch
                {
                    "_enabled" => f with { Group = title, Label = "启用触发任务",
                        Description = "脚本下次启动时读取此开关；保存本身不会执行任务。" },
                    "Exit After Task" => f with { Group = title, Label = "任务结束后退出助手" },
                    _ => f,
                }
                : f).ToArray();
        }
        return fields;
    }

    private static bool SafeOkAp(ScriptSettingField field) => !field.Path.Any(name => name.Contains("账号", StringComparison.Ordinal) ||
        name.Contains("账户", StringComparison.Ordinal) || name.Contains("状态", StringComparison.Ordinal) ||
        name.Contains("时间戳", StringComparison.Ordinal) || name.Contains("mcp", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Start/Stop", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Auto Start", StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ScriptSettingField> Apply(IReadOnlyList<ScriptSettingField> fields,
        IReadOnlyDictionary<string, Rule> rules, bool planOnly, bool allowOtherTaskFields, string? otherGroup = null)
    {
        var accepted = new Dictionary<string, ScriptSettingField>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (field.Path.Length != 1 || !rules.TryGetValue(field.Path[0], out var rule))
            {
                if (allowOtherTaskFields && SafeOkAp(field)) accepted.TryAdd(field.Id, field with { Group = otherGroup ?? field.Group });
                continue;
            }
            if (field.Kind != rule.Kind || planOnly && !rule.Plan ||
                rule.Choices is { } choices && !choices.Any(c => c.Value == field.Value)) continue;
            accepted.TryAdd(field.Id, field with
            {
                Group = rule.Group, Label = rule.Label, Description = rule.Note, Choices = rule.Choices,
                Verify = rule.Min is { } min && rule.Max is { } max ? value =>
                    int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max : null,
            });
        }

        foreach (var (id, field) in accepted.ToArray())
        {
            if (field.Path.Length != 1 || !rules.TryGetValue(field.Path[0], out var rule) ||
                rule.Parent is not { } parent || rule.ParentValue is not { } yes) continue;
            var parentId = ScriptSettingDocument.Pointer([parent]);
            if (accepted.ContainsKey(parentId)) accepted[id] = field with { Requires = [new(parentId, [yes], false)] };
        }

        return accepted.Values.ToArray();
    }
}
