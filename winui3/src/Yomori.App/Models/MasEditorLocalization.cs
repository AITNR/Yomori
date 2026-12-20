using System;
using System.Collections.Generic;
using System.Linq;

namespace Yomori.Models;

public sealed record MasChoicePresentation(
    string Value,
    string DisplayName,
    bool UsedGenericLabel = false);

public sealed record MasFieldPresentation(
    string GroupLabel,
    string Title,
    string Description,
    string InternalPath,
    IReadOnlyList<MasChoicePresentation> Options,
    bool UsedGenericTitle,
    bool UsedGenericGroup,
    bool UsedGenericDescription = false);

public static class MasEditorLocalization
{
    private static readonly Dictionary<string, string> GroupNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["info"] = "基本信息",
        ["run"] = "运行设置",
        ["data"] = "运行结果",
        ["notify"] = "通知设置",
        ["script"] = "脚本设置",
        ["plan"] = "计划设置",
        ["account"] = "账号设置",
        ["user"] = "账号设置",
        ["game"] = "游戏设置",
        ["device"] = "设备设置",
        ["emulator"] = "模拟器设置",
        ["general"] = "通用设置",
        ["common"] = "通用设置",
        ["option"] = "选项设置",
        ["options"] = "选项设置",
        ["service"] = "服务设置",
        ["tools"] = "工具设置",
        ["display"] = "显示设置",
        ["capture"] = "采集设置",
        ["proxy"] = "代理设置",
    };

    private static readonly Dictionary<string, string> FieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["script/Info/RootPath"] = "脚本根目录",
        ["script/Info/Name"] = "脚本名称",
        ["script/Script/ScriptPath"] = "脚本文件",
        ["script/Script/RootPath"] = "脚本根目录",
        ["script/Run/UseAdmin"] = "使用管理员权限",
        ["script/Run/RunAsAdmin"] = "使用管理员权限",
        ["script/Run/Limit"] = "运行次数上限",
        ["script/Run/RunTimeLimit"] = "单次运行时长上限",
        ["script/Run/RunTimesLimit"] = "累计运行次数上限",
        ["script/Run/LastRun"] = "上次运行时间",
        ["script/Run/LastRunStatus"] = "上次运行结果",
        ["account/info/name"] = "账号名称",
        ["account/info/id"] = "账号标识",
        ["account/info/enabled"] = "启用账号",
        ["account/info/mode"] = "账号模式",
        ["account/info/plan_id"] = "关联计划",
        ["account/info/plan_mode"] = "计划模式",
        ["account/info/notes"] = "备注",
        ["account/info/remained_day"] = "剩余天数",
        ["account/info/if_quick_config"] = "启用快捷配置",
        ["account/Data/ProxyTimes"] = "代理使用次数",
        ["account/Data/LastProxyDate"] = "上次代理日期",
        ["account/Data/LastProxyStatus"] = "上次代理状态",
        ["plan/Info/Name"] = "计划名称",
        ["plan/Info/Mode"] = "计划模式",
        ["plan/Info/Days"] = "轮换天数",
    };

    private static readonly Dictionary<string, string> FieldDescriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["script/Info/RootPath"] = "插件运行所需脚本、程序或资源的根目录。",
        ["script/Info/Name"] = "用于在 Yomori 和插件中识别这份脚本配置的名称。",
        ["script/Script/ScriptPath"] = "选择插件实际运行的程序或脚本文件。",
        ["script/Run/UseAdmin"] = "沿用插件声明的管理员权限档；普通插件仍按普通权限运行。",
        ["account/info/name"] = "用于识别此账号的显示名称。",
        ["account/info/enabled"] = "关闭后此账号不会进入本任务的执行队列。",
        ["account/info/mode"] = "共享账号共用托管配置段，独立账号按账号分别保存，原生模式不读写 MAS 配置。",
        ["account/info/plan_id"] = "选择此账号使用的计划，留空或“-”表示未选择。",
        ["account/info/plan_mode"] = "决定此账号如何选取或轮换执行计划。",
        ["account/info/notes"] = "用于记录此账号的用途或状态，不会影响插件执行。",
        ["account/info/remained_day"] = "账号剩余可用天数；不适用时通常保存为 -1。",
        ["account/Data/ProxyTimes"] = "此账号累计使用代理的次数。",
        ["account/Data/LastProxyDate"] = "此账号最近一次通过代理运行的日期。",
        ["account/Data/LastProxyStatus"] = "此账号最近一次通过代理运行时的状态。",
        ["plan/Info/Name"] = "用于在计划列表中识别这份计划。",
        ["plan/Info/Mode"] = "计划模式决定每次运行如何选择具体计划。",
    };

    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> ChoiceNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["account/info/mode"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["shared"] = "共享账号",
                ["independent"] = "独立账号",
                ["native"] = "原生模式",
            },
            ["account/info/plan_mode"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Fixed"] = "固定计划",
                ["ALL"] = "全部计划",
                ["Weekly"] = "每周计划",
                ["Rotate"] = "轮换计划",
                ["-"] = "不选择计划",
            },
            ["plan/Info/Mode"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ALL"] = "全部计划",
                ["Weekly"] = "每周计划",
                ["Rotate"] = "轮换计划",
                ["Fixed"] = "固定计划",
            },
            ["script/Run/Channel"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["stable"] = "稳定版",
                ["beta"] = "测试版",
            },
        };

    private static readonly IReadOnlyDictionary<string, string> GenericChoiceNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AutoProxy"] = "自动代理",
            ["ScriptConfig"] = "脚本配置",
            ["ScriptView"] = "脚本查看",
            ["true"] = "开启",
            ["false"] = "关闭",
        };

    public static MasFieldPresentation Present(MasConfigField field,
        int fieldFallbackIndex = 1, int groupFallbackIndex = 1, string? pluginId = null)
    {
        var title = PreferredText(
            field.ChineseLabel.Length > 0 ? field.ChineseLabel : field.Label,
            FindFieldName(field, pluginId),
            out var genericTitle);
        if (genericTitle)
        {
            var baseTitle = GenericFieldTitle(field.Kind);
            title = fieldFallbackIndex > 1 ? $"{baseTitle} {fieldFallbackIndex}" : baseTitle;
        }

        var description = PreferredText(
            field.ChineseDescription.Length > 0 ? field.ChineseDescription : field.Description,
            FindFieldDescription(field),
            out var genericDescription);
        if (genericDescription)
            description = GenericFieldDescription(field.Kind);

        var groupLabel = FindGroupName(field.Group, pluginId, field.ChineseGroupLabel);
        var genericGroup = groupLabel.Length == 0;
        if (genericGroup)
        {
            groupLabel = groupFallbackIndex > 1 ? $"其他设置 {groupFallbackIndex}" : "其他设置";
        }

        var options = field.Options
            .Select((value, index) => ResolveChoice(field, value, index + 1, pluginId))
            .ToArray();
        return new MasFieldPresentation(groupLabel, title, description, field.Path, options,
            genericTitle, genericGroup, genericDescription);
    }

    public static MasChoicePresentation PresentChoice(MasConfigField field, string value,
        int fallbackOrdinal = 1, string? pluginId = null) =>
        ResolveChoice(field, value, fallbackOrdinal, pluginId);

    public static string GroupDisplay(string group, int fallbackOrdinal = 1, string? pluginId = null)
    {
        var label = FindGroupName(group, pluginId, string.Empty);
        if (label.Length > 0) return label;
        return fallbackOrdinal > 1 ? $"其他设置 {fallbackOrdinal}" : "其他设置";
    }

    public static string ChoiceDisplay(MasConfigField field, string value,
        int fallbackOrdinal = 1, string? pluginId = null) =>
        ResolveChoice(field, value, fallbackOrdinal, pluginId).DisplayName;

    public static IReadOnlyDictionary<string, int> BuildGenericGroupOrdinals(
        IEnumerable<MasConfigField> fields, string? pluginId = null)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (FindGroupName(field.Group, pluginId, field.ChineseGroupLabel).Length > 0 ||
                result.ContainsKey(field.Group))
                continue;
            result[field.Group] = result.Count + 1;
        }
        return result;
    }

    private static MasChoicePresentation ResolveChoice(MasConfigField field, string value,
        int fallbackOrdinal, string? pluginId)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return new MasChoicePresentation(value, "未选择");
        if (field.ChineseOptionLabels.Count > 0 &&
            field.ChineseOptionLabels.TryGetValue(trimmed, out var localized))
            return new MasChoicePresentation(value, localized);

        var key = FieldKey(field);
        if (!string.IsNullOrWhiteSpace(pluginId) &&
            MasEditorLocalizationCatalog.ChoiceTitles.TryGetValue(pluginId, out var catalogChoices) &&
            catalogChoices.TryGetValue(key, out var catalogValues) &&
            catalogValues.TryGetValue(trimmed, out var catalogLabel))
            return new MasChoicePresentation(value, catalogLabel);

        if (ChoiceNames.TryGetValue(key, out var choices) &&
            choices.TryGetValue(trimmed, out var display))
            return new MasChoicePresentation(value, display);
        if (GenericChoiceNames.TryGetValue(trimmed, out display))
            return new MasChoicePresentation(value, display);
        if (ContainsChinese(value))
            return new MasChoicePresentation(value, value);
        var fallback = fallbackOrdinal > 1 ? $"自定义选项 {fallbackOrdinal}" : "自定义选项";
        return new MasChoicePresentation(value, fallback, UsedGenericLabel: true);
    }

    private static string FindFieldName(MasConfigField field, string? pluginId)
    {
        var key = FieldKey(field);
        if (!string.IsNullOrWhiteSpace(pluginId) &&
            MasEditorLocalizationCatalog.FieldTitles.TryGetValue(pluginId, out var titles) &&
            titles.TryGetValue(key, out var title))
            return title;
        if (FieldNames.TryGetValue(key, out var value)) return value;
        if (field.Kind == "secret")
            return field.Section.Equals("account", StringComparison.OrdinalIgnoreCase) ? "账号密码" : "访问凭据";
        return string.Empty;
    }

    private static string FindFieldDescription(MasConfigField field)
    {
        var key = FieldKey(field);
        if (FieldDescriptions.TryGetValue(key, out var value)) return value;
        return string.Empty;
    }

    private static string FindGroupName(string group, string? pluginId, string supplied)
    {
        if (supplied.Trim().Length > 0) return supplied.Trim();
        if (!string.IsNullOrWhiteSpace(pluginId) &&
            MasEditorLocalizationCatalog.GroupTitles.TryGetValue(pluginId, out var groups) &&
            groups.TryGetValue(group, out var label))
            return label;
        return GroupNames.TryGetValue(group, out label) ? label : string.Empty;
    }

    private static string PreferredText(string supplied, string mapped, out bool usedGeneric)
    {
        usedGeneric = false;
        if (ContainsChinese(supplied)) return supplied.Trim();
        if (mapped.Length > 0) return mapped;
        usedGeneric = true;
        return string.Empty;
    }

    private static string FieldKey(MasConfigField field) =>
        $"{field.Section}/{field.Group}/{field.Field}";

    private static string GenericFieldTitle(string kind) => kind switch
    {
        "bool" => "开关配置项",
        "enum" => "选项配置项",
        "int" or "number" => "数字配置项",
        "path" => "路径配置项",
        "json" => "JSON 配置项",
        "secret" => "凭据配置项",
        _ => "文本配置项",
    };

    private static string GenericFieldDescription(string kind) => kind switch
    {
        "bool" => "由插件声明的开关配置，保存时保持原始值。",
        "enum" => "由插件声明的选项配置，保存时会使用原始协议值。",
        "int" or "number" => "由插件声明的数字配置，保存时保持数值类型。",
        "path" => "填写插件需要的文件或目录路径。",
        "json" => "填写有效的 JSON 配置，保存时保持原始结构。",
        "secret" => "此配置以加密方式保存，不会显示在日志或摘要中。",
        _ => "由插件声明的文本配置，保存时保持原始内容。",
    };

    private static bool ContainsChinese(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var character in text)
        {
            if (character is >= '\u3400' and <= '\u9fff') return true;
        }
        return false;
    }
}
