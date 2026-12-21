using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class TasksPage
{
    private sealed class MasFieldBinding
    {
        internal MasConfigField Field { get; init; } = null!;
        internal FrameworkElement Input { get; init; } = null!;
        internal Action Save { get; init; } = static () => { };
        internal Func<bool> HasPendingChanges { get; init; } = static () => false;
    }

    private static string MasModeLabel(string mode) => mode switch
    {
        "AutoProxy" => "自动代理（AutoProxy）",
        "ScriptConfig" => "脚本配置（ScriptConfig）",
        "ScriptView" => "脚本查看（ScriptView）",
        _ => mode,
    };

    private static bool MasRequiresElevation(MasComponents.Package component) =>
        component.RequiresElevation || component.Permissions.Any(permission =>
            permission.Contains("管理员", StringComparison.Ordinal) ||
            permission.Contains("admin", StringComparison.OrdinalIgnoreCase) ||
            permission.Contains("elevat", StringComparison.OrdinalIgnoreCase) ||
            permission.Contains("UAC", StringComparison.OrdinalIgnoreCase) ||
            permission.Contains("提权", StringComparison.Ordinal));

    private static (bool HasField, bool Enabled, string Path) MasElevationFields(JsonNode? node)
    {
        var firstPath = string.Empty;
        var enabledPath = string.Empty;
        void Visit(JsonNode? current, string prefix, int depth)
        {
            if (current is null || depth > 8) return;
            if (current is JsonObject obj)
            {
                foreach (var (key, value) in obj)
                {
                    var path = prefix.Length == 0 ? key : prefix + "." + key;
                    var normalized = key.Replace("_", string.Empty).ToLowerInvariant();
                    if (normalized is "useadmin" or "runasadmin")
                    {
                        if (firstPath.Length == 0) firstPath = path;
                        if (enabledPath.Length == 0 && value is JsonValue scalar &&
                            ((scalar.TryGetValue<bool>(out var flag) && flag) ||
                             (scalar.TryGetValue<string>(out var text) && text.Trim().Length > 0 &&
                              !string.Equals(text.Trim(), "false", StringComparison.OrdinalIgnoreCase) &&
                              text.Trim() != "0")))
                            enabledPath = path;
                        continue;
                    }
                    Visit(value, path, depth + 1);
                }
            }
            else if (current is JsonArray array)
            {
                for (var index = 0; index < array.Count; index++)
                    Visit(array[index], $"{prefix}[{index}]", depth + 1);
            }
        }
        Visit(node, string.Empty, 0);
        return (firstPath.Length > 0, enabledPath.Length > 0, enabledPath.Length > 0 ? enabledPath : firstPath);
    }

    private static string? MasElevationConfigNotice(MasComponents.Package component, MasProfile? profile)
    {
        if (profile is null) return null;
        var elevation = MasElevationFields(profile.Script);
        if (component.InheritAdmin)
            return elevation.HasField
                ? $"配置字段 {elevation.Path} 保留原值，但实际管理员权限由 Yomori 权限档决定，不按该字段调用 runas 或触发 UAC。"
                : "配置中的 UseAdmin 等提权字段（如存在）保留原值，实际管理员权限由 Yomori 权限档决定，不调用 runas 或触发 UAC。";
        if (!elevation.Enabled) return null;
        return $"普通插件不能申请管理员权限：当前配置仍包含 {elevation.Path}，该字段不会触发提权或 UAC；需要管理员权限的动作会被拒绝或按普通权限限制执行。";
    }

    private static readonly string[] MasUnsupportedDeviceFields =
        { "game_id", "device_id", "GameId", "DeviceId", "GameID" };

    private static string[] MasAccountDeviceBindings(JsonObject user)
    {
        var game = user["game"] as JsonObject ?? user["Game"] as JsonObject;
        if (game is null) return Array.Empty<string>();
        return MasUnsupportedDeviceFields
            .Where(name => game[name] is JsonValue value && value.TryGetValue<string>(out var text) &&
                !string.IsNullOrWhiteSpace(text) && text.Trim() != "-")
            .ToArray();
    }

    private static bool MasRemoveAccountDeviceBindings(JsonObject user)
    {
        var removed = false;
        foreach (var groupName in new[] { "game", "Game" })
        {
            if (user[groupName] is not JsonObject game) continue;
            foreach (var field in MasUnsupportedDeviceFields)
            {
                if (game[field] is not JsonValue value || !value.TryGetValue<string>(out var text) ||
                    string.IsNullOrWhiteSpace(text) || text.Trim() == "-") continue;
                game.Remove(field);
                removed = true;
            }
        }
        return removed;
    }

    private static List<string> MasUnsupportedDeviceAccounts(MasProfile profile)
    {
        var result = new List<string>();
        var previous = profile.SelectedAccountId;
        try
        {
            var ids = profile.AccountIds;
            for (var index = 0; index < ids.Count; index++)
            {
                var uid = ids[index];
                if (!profile.SelectAccount(uid) || !profile.AccountEnabled) continue;
                if (MasAccountDeviceBindings(profile.User).Length == 0) continue;
                var name = profile.AccountDisplayName(uid).Trim();
                result.Add(name.Length == 0 ? $"账号 {index + 1}" : $"账号 {index + 1}「{name}」");
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(previous)) profile.SelectAccount(previous);
        }
        return result;
    }

    private static string MasUnsupportedDeviceMessage(IReadOnlyList<string> accounts) =>
        "当前宿主不支持由 MAS 接管游戏与模拟器设备。以下已启用账号仍保存了 game/device 绑定：" +
        string.Join("、", accounts) +
        "。请在编辑配置时点击「解除当前账号的设备绑定」，或手动删除 game / Game 下的 game_id、device_id、GameId、DeviceId、GameID（留空或改为「-」）；" +
        "也可以停用或删除该账号后再保存或加入队列。";

    private bool IsControllerMainMasSession(string channelId)
    {
        var environment = LibraryOwner is null ? channelId : LibraryEnvironment;
        return string.IsNullOrWhiteSpace(environment) && !ScriptRunsOnRemoteHost(environment);
    }

    private static (bool CanRun, string Reason, string Summary) MasExecutionState(
        MasComponents.Package component, bool remote, bool mainSession)
    {
        if (component.Community)
        {
            const string communitySummary = "执行方式：本机社区插件 · 权限档：普通权限";
            if (remote)
                return (false, "社区插件仅支持本机执行，不支持跨电脑或远端通道。", communitySummary);
            if (component.ScriptType.Length == 0 || component.Editor is null)
                return (false, "社区插件缺少可用的插件声明，请按同一版本在 MAS 插件中心重新安装。", communitySummary);
            return (true, string.Empty, communitySummary +
                "（社区插件不进入官方受信组件清单，只按声明的 MAS 后端/SDK 兼容性安装，不逐项检测插件代码）。");
        }
        var summary = (mainSession
                ? "执行方式：主控本机真实主会话"
                : remote
                    ? "执行方式：目标电脑的独立用户会话"
                    : "执行方式：当前目标账户的独立用户会话")
            + " · 权限档：" + MasCatalog.PrivilegeLabel(component);
        if (component.ScriptType.Length == 0 || component.Editor is null)
            return (false, "该目录项不是可执行的脚本插件，只能作为模拟器、工具、服务或依赖浏览，不能加入任务队列。", summary);
        if (!component.InheritAdmin && MasRequiresElevation(component))
        {
            return (false, mainSession
                ? "该插件属于普通权限档，但声明需要管理员权限或 UAC 提权；普通插件不能申请管理员权限，Yomori 不会提权或触发 UAC，不能加入主控本机主会话队列。"
                : "该插件属于普通权限档，但声明要求管理员权限或 UAC 提权；普通插件不能申请管理员权限，Yomori 不会提权或触发 UAC，不能加入执行队列。", summary);
        }
        if (mainSession)
        {
            if (component.SupportsMainExecution)
                return (true, string.Empty, summary + (component.InheritAdmin
                    ? "（插件声明支持主控主会话执行；沿用当前管理员权限需运行该任务的进程已提升且目标会话已登录，不触发 UAC）。"
                    : "（插件声明支持主控主会话执行）。"));
            if (component.SupportsExecution)
                return (false, "该插件仅声明独立用户执行会话，不能加入主控本机主会话队列；请改用带会话代理的通道。", summary);
            return (false, "该插件未声明主控本机主会话执行，仅可安装，不能加入执行队列。", summary);
        }
        if (remote && !MasRemoteTransport.Enabled)
            return (false, "跨电脑 MAS 执行默认关闭；需在主控端与目标代理显式设置 YOMORI_ENABLE_REMOTE_MAS=1 并重启后才可使用。", summary);
        if (remote)
        {
            try
            {
                MasComponents.RequireRemoteCompatible(component);
            }
            catch (InvalidOperationException error)
            {
                FailureLog.Write("mas.remote.compat", error, level: FailureLog.Level.Info);
                return (false, error.Message, summary);
            }
        }
        if (!component.SupportsExecution)
            return (false, "该插件未通过本地用户独立执行会话声明（需同时声明 AutoProxy 与有效的 execution_session_check），仅可安装，不能加入执行队列。", summary);
        if (!component.SupportsMode("AutoProxy"))
            return (false, "该插件未声明 AutoProxy 执行模式，仅可安装，不能加入执行队列。", summary);
        return (true, string.Empty, summary + (component.InheritAdmin
            ? "（插件声明支持 AutoProxy 与 execution_session_check；沿用当前管理员权限需通道代理已提升且目标会话已登录，旧代理需更新并重连）。"
            : "（插件声明支持 AutoProxy 与 execution_session_check）。"));
    }

    private static string MasDeclarationSummary(MasComponents.Package component, MasProfile? profile,
        TaskConfig? task, bool remote, bool mainSession)
    {
        var state = MasExecutionState(component, remote, mainSession);
        var lines = new List<string> { state.Summary };
        if (state.Reason.Length > 0) lines.Add("运行限制：" + state.Reason);
        lines.Add(MasCatalog.PrivilegeExplanation(component));
        if (MasElevationConfigNotice(component, profile) is { } notice) lines.Add(notice);
        var modes = component.SupportedModes.Length == 0
            ? "未声明"
            : string.Join("、", component.SupportedModes.Select(MasModeLabel));
        lines.Add($"声明模式：{modes} · 独立用户会话：{(component.SupportsExecution ? "支持" : "不支持")} · 主控主会话：{(component.SupportsMainExecution ? "支持" : "不支持")}");
        lines.Add($"入口模块：{component.Plugin.Entry}（{component.Module} · {component.ScriptType}）");
        if (task is { ScriptPath.Length: > 0 })
            lines.Add($"任务入口路径：{task.ScriptPath}");
        lines.Add("声明依赖：" + (component.Dependencies.Length == 0 ? "未声明" : string.Join("；", component.Dependencies)));
        lines.Add($"许可与来源：{component.License} · {component.Source}");
        if (component.Permissions.Length > 0)
            lines.Add("运行权限：" + string.Join("；", component.Permissions));
        var fields = MasFieldSummary(profile, component.Editor ?? MasEditorSchema.Legacy(component.ScriptType));
        if (fields.Length > 0) lines.Add("可用配置：" + fields);
        if (profile is not null)
        {
            var planText = profile.UsesPlanMap
                ? $"{profile.PlanIds.Count} 个计划表"
                : profile.SupportsBetterGiPlan ? "一条龙计划已解析" : "不使用计划表";
            lines.Add($"已解析账号/计划：{profile.AccountCount} 个账号 · {planText}");
        }
        return string.Join("\n", lines);
    }

    private static string MasFieldSummary(MasProfile? profile, MasEditorSchema schema)
    {
        var parts = new List<string>();
        if (schema.HasScriptRoot)
            parts.Add($"{(schema.ScriptRootIsFile ? "脚本文件" : "脚本根目录")}（{(schema.ScriptRootIsFile ? "文件" : "目录")}）");
        if (schema.HasScriptName) parts.Add("脚本名称");
        parts.Add($"账号配置：{MasEditorLocalization.GroupDisplay(schema.AccountPath)}");
        if (schema.HasAccountId) parts.Add("账号标识");
        if (schema.HasAccountPassword) parts.Add("密码字段（加密保存）");
        if (schema.HasPlanMap)
            parts.Add("关联计划 → 计划名称");
        else if (schema.HasPlanJson)
            parts.Add("计划配置");
        if (profile is not null)
        {
            var scriptFieldCount = profile.AvailableScriptFields.Count;
            if (scriptFieldCount > 0) parts.Add($"声明脚本字段 {scriptFieldCount} 项");
            var accountFieldCount = profile.AvailableAccountFields.Count;
            if (accountFieldCount > 0) parts.Add($"声明账号字段 {accountFieldCount} 项");
            var planFieldCount = profile.PlanIds
                .SelectMany(uid => profile.AvailablePlanFields(uid))
                .Select(field => field.Path)
                .Distinct(StringComparer.Ordinal)
                .Count();
            if (planFieldCount > 0) parts.Add($"声明计划字段 {planFieldCount} 项");
        }
        return string.Join("；", parts);
    }

    private static string MasInstallConfirmationText(MasListing listing, MasComponents.Package package,
        MasComponents.DisplayStatus? status, bool remote, bool mainSession, bool remoteSelection = false)
    {
        var state = MasExecutionState(package, remote, mainSession);
        var modes = package.SupportedModes.Length == 0
            ? "未声明"
            : string.Join("、", package.SupportedModes.Select(MasModeLabel));
        var runtimePermissions = package.RuntimePermissions.Length == 0
            ? "未声明"
            : string.Join("；", package.RuntimePermissions);
        var lines = new List<string>
        {
            $"插件：{listing.Name} · {package.Version}",
            $"包名：{package.Name}",
            $"入口模块：{package.Module} · {package.Plugin.Entry}",
            $"来源：{package.Source}",
            $"许可证：{package.License}",
            "依赖：" + (package.Dependencies.Length == 0 ? "未声明" : string.Join("；", package.Dependencies)),
            "运行权限：" + (package.Permissions.Length == 0 ? "未声明" : string.Join("；", package.Permissions)),
            "运行环境权限：" + runtimePermissions,
            $"声明模式：{modes}",
            state.Summary,
            MasCatalog.PrivilegeExplanation(package),
        };
        if (state.Reason.Length > 0) lines.Add("运行限制：" + state.Reason);
        if (remoteSelection)
        {
            lines.Add("跨机执行由目标代理按同一受信组件清单核对来源、权限与哈希，并下载所需运行时与插件；主控端无需本地安装。");
        }
        else
        {
            lines.Add(status is null
                ? "实际下载量将在安装时根据当前组件状态确定。"
                : status.BundledRuntimeNeeded
                    ? $"MAS 后端运行时随安装包内置；预计只需下载插件 {status.MissingBytes / 1048576d:F1} MiB。"
                    : $"预计下载：{status.MissingBytes / 1048576d:F1} MiB；已就绪的私有运行时或组件不会重复下载。");
            if (status?.Installed is { } installed && installed.Plugin.Hash != package.Plugin.Hash)
            {
                lines.Add($"将更新已安装的 {installed.Version}。新版本先写入独立目录并核对哈希；正在运行的任务继续使用旧版，" +
                    "安装失败或验证不通过时保留原可用版本，不覆盖正在使用的文件。");
            }
            else
            {
                lines.Add("安装先写入独立版本目录并核对哈希；失败时不会替换现有可用组件。");
            }
        }
        return string.Join("\n", lines);
    }

    private static string MasFieldText(JsonNode? node)
    {
        if (node is null) return string.Empty;
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        return node.ToJsonString();
    }

    private static bool MasFieldNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue json) return false;
        if (json.TryGetValue<double>(out value)) return true;
        if (json.TryGetValue<long>(out var integer))
        {
            value = integer;
            return true;
        }
        return false;
    }

    private static bool TryMasBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue json && json.TryGetValue<bool>(out value)) return true;
        value = false;
        return false;
    }

    private static bool TryReadMasNumber(NumberBox box, out double value)
    {
        value = box.Value;
        if (!double.IsNaN(value)) return true;
        var text = (box.Text ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
               double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
    }

    private static JsonNode? ValidateMasField(MasConfigField field, string displayLabel, JsonNode? value)
    {
        if (!field.Required) return value;
        var empty = value is null || value is JsonValue json &&
            json.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text);
        if (empty) throw new InvalidDataException($"“{displayLabel}”为必填项。");
        return value;
    }

    private static MasFieldBinding BuildMasFieldBinding(MasConfigField field,
        MasFieldPresentation presentation,
        Func<MasConfigField, JsonNode?> read, Action<MasConfigField, JsonNode?> write,
        string? pluginId)
    {
        var current = read(field);
        var committed = current?.DeepClone();
        var header = presentation.Title;
        var currentEnumValue = field.Kind == "enum" ? MasFieldText(current).Trim() : string.Empty;
        var unknownEnumValue = field.Kind == "enum" && currentEnumValue.Length > 0 &&
            !field.Options.Any(option =>
                string.Equals(option, currentEnumValue, StringComparison.OrdinalIgnoreCase));
        FrameworkElement input;
        Action save;
        Func<bool> hasPendingChanges;
        switch (field.Kind)
        {
            case "bool":
            {
                var initial = TryMasBool(committed, out var initialBool) ? initialBool : false;
                var edited = false;
                var toggle = new ToggleSwitch
                {
                    Header = header,
                    OnContent = "开启",
                    OffContent = "关闭",
                    IsOn = initial,
                };
                toggle.Toggled += (_, _) => edited = true;
                input = toggle;
                bool IsModified() => TryMasBool(committed, out var saved)
                    ? toggle.IsOn != saved
                    : edited;
                hasPendingChanges = IsModified;
                save = () =>
                {
                    if (!IsModified()) return;
                    var value = ValidateMasField(field, header, JsonValue.Create(toggle.IsOn));
                    write(field, value);
                    committed = value?.DeepClone();
                    edited = false;
                };
                break;
            }
            case "enum" when field.HasOptions:
            {
                var text = MasFieldText(current);
                var options = presentation.Options.ToList();
                if (text.Length > 0 &&
                    !options.Any(option => string.Equals(option.Value, text, StringComparison.Ordinal)))
                {
                    options.Insert(0, MasEditorLocalization.PresentChoice(
                        field, text, options.Count + 1, pluginId));
                }
                var selected = options.FirstOrDefault(option =>
                    string.Equals(option.Value, text, StringComparison.Ordinal));
                var picker = new ComboBox
                {
                    Header = header,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    PlaceholderText = "未选择",
                    ItemsSource = options,
                    DisplayMemberPath = nameof(MasChoicePresentation.DisplayName),
                    SelectedItem = selected,
                };
                input = picker;
                bool IsModified()
                {
                    var selectedText = ((picker.SelectedItem as MasChoicePresentation)?.Value ?? string.Empty).Trim();
                    return !string.Equals(selectedText, MasFieldText(committed).Trim(), StringComparison.Ordinal);
                }
                hasPendingChanges = IsModified;
                save = () =>
                {
                    if (!IsModified()) return;
                    var valueText = ((picker.SelectedItem as MasChoicePresentation)?.Value ?? string.Empty).Trim();
                    JsonNode? value = valueText.Length == 0 ? null : JsonValue.Create(valueText);
                    write(field, ValidateMasField(field, header, value));
                    committed = value?.DeepClone();
                };
                break;
            }
            case "secret":
            {
                var box = new PasswordBox { Header = header, Password = MasFieldText(current) };
                input = box;
                bool IsModified() =>
                    !string.Equals(box.Password ?? string.Empty, MasFieldText(committed), StringComparison.Ordinal);
                hasPendingChanges = IsModified;
                save = () =>
                {
                    if (!IsModified()) return;
                    var value = box.Password ?? string.Empty;
                    JsonNode? node = value.Length == 0 ? null : JsonValue.Create(value);
                    write(field, ValidateMasField(field, header, node));
                    committed = node?.DeepClone();
                };
                break;
            }
            case "int":
            case "number":
            {
                var number = MasFieldNumber(current, out var parsedNumber) ? parsedNumber : double.NaN;
                var box = new NumberBox
                {
                    Header = header,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    AcceptsExpression = false,
                    SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
                    SmallChange = field.Kind == "int" ? 1 : 0.1,
                    Value = number,
                };
                input = box;
                bool IsModified()
                {
                    var hasCurrent = MasFieldNumber(committed, out var currentNumber);
                    if (TryReadMasNumber(box, out var parsed))
                        return !hasCurrent || parsed != currentNumber;
                    var raw = (box.Text ?? string.Empty).Trim();
                    return raw.Length > 0 || hasCurrent;
                }
                hasPendingChanges = IsModified;
                save = () =>
                {
                    if (!IsModified()) return;
                    if (!TryReadMasNumber(box, out var parsed))
                    {
                        var empty = ValidateMasField(field, header, null);
                        write(field, empty);
                        committed = empty?.DeepClone();
                        return;
                    }
                    if (!double.IsFinite(parsed))
                        throw new InvalidDataException($"“{header}”不是有效的数值。");
                    JsonNode? value;
                    if (field.Kind == "int")
                    {
                        if (Math.Truncate(parsed) != parsed || parsed < long.MinValue || parsed > long.MaxValue)
                            throw new InvalidDataException($"“{header}”必须是整数。");
                        value = JsonValue.Create((long)parsed);
                    }
                    else
                    {
                        value = JsonValue.Create(parsed);
                    }
                    var validated = ValidateMasField(field, header, value);
                    write(field, validated);
                    committed = validated?.DeepClone();
                };
                break;
            }
            case "json":
            {
                var box = new TextBox
                {
                    Header = header,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    MinHeight = 72,
                    Text = current is null ? string.Empty : current.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                };
                input = box;
                bool IsModified()
                {
                    var text = (box.Text ?? string.Empty).Trim();
                    if (text.Length == 0) return committed is not null;
                    try
                    {
                        var parsed = JsonNode.Parse(text,
                            nodeOptions: new JsonNodeOptions { PropertyNameCaseInsensitive = false },
                            documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
                        return !JsonNode.DeepEquals(parsed, committed);
                    }
                    catch (JsonException error)
                    {
                        FailureLog.Write("mas.profile.field-json-dirty", error, level: FailureLog.Level.Info);
                        return true;
                    }
                }
                hasPendingChanges = IsModified;
                save = () =>
                {
                    if (!IsModified()) return;
                    var text = (box.Text ?? string.Empty).Trim();
                    JsonNode? parsed = null;
                    if (text.Length == 0)
                    {
                        var empty = ValidateMasField(field, header, null);
                        write(field, empty);
                        committed = empty?.DeepClone();
                        return;
                    }
                    try
                    {
                        parsed = JsonNode.Parse(text, nodeOptions: new JsonNodeOptions { PropertyNameCaseInsensitive = false },
                            documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
                    }
                    catch (JsonException error)
                    {
                        FailureLog.Write("mas.profile.field-json", error, level: FailureLog.Level.Info);
                        throw new InvalidDataException($"“{header}”不是有效的 JSON。", error);
                    }
                    var validated = ValidateMasField(field, header, parsed);
                    write(field, validated);
                    committed = validated?.DeepClone();
                };
                break;
            }
            default:
            {
                var box = new TextBox
                {
                    Header = header,
                    Text = MasFieldText(current),
                    PlaceholderText = field.Kind == "path" ? "输入完整路径" : string.Empty,
                };
                input = box;
                bool IsModified() =>
                    !string.Equals(box.Text ?? string.Empty, MasFieldText(committed), StringComparison.Ordinal);
                hasPendingChanges = IsModified;
                save = () =>
                {
                    if (!IsModified()) return;
                    var raw = box.Text ?? string.Empty;
                    var value = field.Kind == "path" ? raw.Trim() : raw;
                    JsonNode? node = value.Length == 0 ? null : JsonValue.Create(value);
                    write(field, ValidateMasField(field, header, node));
                    committed = node?.DeepClone();
                };
                break;
            }
        }
        AutomationProperties.SetName(input, header);
        var helpText = unknownEnumValue
            ? $"{presentation.InternalPath}；当前原始值：{currentEnumValue}"
            : presentation.InternalPath;
        AutomationProperties.SetHelpText(input, helpText);
        return new MasFieldBinding
        {
            Field = field,
            Input = input,
            Save = save,
            HasPendingChanges = hasPendingChanges,
        };
    }

    private static void AddMasFieldControls(StackPanel panel, List<MasFieldBinding> bindings,
        IEnumerable<MasConfigField> fields, Func<MasConfigField, JsonNode?> read,
        Action<MasConfigField, JsonNode?> write, string? pluginId,
        IReadOnlyDictionary<string, int>? genericGroupOrdinals = null)
    {
        string? group = null;
        var genericFieldCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var presentation = MasEditorLocalization.Present(field, pluginId: pluginId);
            var fieldFallbackIndex = 1;
            if (presentation.UsedGenericTitle)
            {
                var fieldKey = $"{field.Group}\u001f{field.Kind}";
                fieldFallbackIndex = genericFieldCounts.TryGetValue(fieldKey, out var count) ? count + 1 : 1;
                genericFieldCounts[fieldKey] = fieldFallbackIndex;
            }
            var groupFallbackIndex = 1;
            if (presentation.UsedGenericGroup)
            {
                if (genericGroupOrdinals is null ||
                    !genericGroupOrdinals.TryGetValue(field.Group, out groupFallbackIndex))
                    groupFallbackIndex = 1;
            }
            if (fieldFallbackIndex > 1 || groupFallbackIndex > 1)
                presentation = MasEditorLocalization.Present(
                    field, fieldFallbackIndex, groupFallbackIndex, pluginId);
            if (!string.Equals(group, field.Group, StringComparison.Ordinal))
            {
                group = field.Group;
                panel.Children.Add(new TextBlock
                {
                    Text = presentation.GroupLabel,
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Margin = new Thickness(0, 4, 0, 0),
                    Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
                });
            }
            var binding = BuildMasFieldBinding(field, presentation, read, write, pluginId);
            bindings.Add(binding);
            panel.Children.Add(binding.Input);
            panel.Children.Add(new TextBlock
            {
                Text = presentation.Description,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11,
                Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
            });
        }
    }

    private void RefreshMasSummary(TaskConfig? task, bool refreshOnComplete = true)
    {
        if (MasSection is null) return;
        if (task is null || task.MasPlugin is null || !task.IsScriptTask)
        {
            MasSection.Visibility = Visibility.Collapsed;
            return;
        }

        MasSection.Visibility = Visibility.Visible;
        var remote = ScriptRunsOnRemoteHost(task);
        var communityTask = MasPluginResolver.IsCommunity(task);
        var status = remote || communityTask ? null : MasComponents.GetDisplayStatus(task.MasPlugin);
        var component = communityTask
            ? MasPluginResolver.Resolve(task, remote)
            : (!remote ? status?.Installed : null) ?? MasComponents.FindTarget(task.MasPlugin);
        if (!remote && !communityTask && status is null && refreshOnComplete && component is not null)
            _ = RefreshMasSummaryWhenReadyAsync(task);
        var mainSession = IsControllerMainMasSession(task.ChannelId);
        MasPluginTitle.Text = component is null
            ? communityTask ? $"MAS 任务 · 社区插件 {task.MasPlugin}" : $"MAS 任务 · {task.MasPlugin}"
            : component.Community
                ? $"{component.DisplayName} · {component.ScriptType} · 社区插件 {component.Version} · 普通权限"
                : $"{component.DisplayName} · {component.ScriptType} · 受信清单版本 {component.Version} · {MasCatalog.PrivilegeLabel(component)}";
        var lines = new List<string>();
        if (component is null)
            if (communityTask)
                lines.Add(remote
                    ? "社区插件仅支持在本机执行，不支持跨电脑或远端通道。"
                    : "社区插件缺失或文件校验失败；请在 MAS 插件中心按同一版本重新安装，原任务配置与凭据已保留。");
            else
                lines.Add("当前没有可用于此插件的受信安装包；这是本机安装状态，不代表 AUTO-MAS 未适配。");
        else
        {
            var state = MasExecutionState(component, remote, mainSession);
            if (communityTask)
            {
                if (!remote && !component.Ready)
                    lines.Add("社区插件文件校验失败或缺失，请按同一版本在 MAS 插件中心重新安装。");
                else if (!state.CanRun)
                    lines.Add(state.Reason);
                else
                    lines.Add(state.Summary);
            }
            else if (!remote && status is null)
                lines.Add("组件状态尚未确认；执行前仍会检查。");
            else if (!remote && status?.Installed is null)
                lines.Add("未检测到可用组件，请通过 MAS 插件中心查看。");
            else if (!state.CanRun)
                lines.Add(state.Reason);
            else
                lines.Add(state.Summary);
            lines.Add(MasCatalog.PrivilegeExplanation(component));
            var modes = component.SupportedModes.Length == 0
                ? "未声明"
                : string.Join("、", component.SupportedModes.Select(MasModeLabel));
            lines.Add($"声明模式：{modes} · 独立用户会话：{(component.SupportsExecution ? "支持" : "不支持")} · 主控主会话：{(component.SupportsMainExecution ? "支持" : "不支持")}");
            lines.Add($"入口：{component.Module} · {component.ScriptType} · {component.Plugin.Entry.Replace((char)92, '/')}");
            if (component.Dependencies.Length > 0)
                lines.Add("依赖：" + string.Join("；", component.Dependencies));
            if (component.Permissions.Length > 0)
                lines.Add("运行权限：" + string.Join("；", component.Permissions));
            if (remote)
            {
                lines.Add(MasRemoteTransport.Enabled
                    ? "跨电脑 MAS 执行已显式开启，采用目标受信声明版本；主控本地是否安装不影响。主控端与目标代理都需设置 YOMORI_ENABLE_REMOTE_MAS=1，且目标代理需为支持该能力的版本。"
                    : "跨电脑 MAS 执行默认关闭；需在主控端与目标代理显式设置 YOMORI_ENABLE_REMOTE_MAS=1 并重启后才可使用。");
            }
        }

        try
        {
            var json = task.ReadMasProfileJson();
            if (json is null)
            {
                lines.Add("尚未配置账号、脚本与计划，请点击编辑。");
            }
            else
            {
                var profile = MasProfile.Parse(json, component?.ScriptType ?? string.Empty, component?.Editor);
                lines.Add(profile.Describe());
                if (component is not null && MasElevationConfigNotice(component, profile) is { } notice)
                    lines.Add(notice);
                var bound = MasUnsupportedDeviceAccounts(profile);
                if (bound.Count > 0) lines.Add(MasUnsupportedDeviceMessage(bound));
                if (task.MasProfileJson is null && MasProfile.ReadLegacyFile(task.ScriptPath) is not null)
                    lines.Add("当前读取旧版 yomori-mas.json；编辑并保存后会加密写入任务配置，旧文件保持不变。");
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.profile.summary", error);
            lines.Add("现有 MAS 配置无法读取或已损坏，请重新编辑保存。");
        }
        MasProfileSummary.Text = string.Join("\n", lines);
        MasProfileHint.Text = "账号、声明的配置字段与计划按插件声明编辑；全部账号、ID、凭据与计划正文整体经当前 Windows 账户的 DPAPI 加密保存在任务配置中，不写入日志。";
        MasEditButton.IsEnabled = VM.CanEdit && !VM.IsRunning;
    }

    private async Task RefreshMasSummaryWhenReadyAsync(TaskConfig task)
    {
        await MasComponents.RefreshDisplayStatusesAsync();
        if (_isPageLoaded && ReferenceEquals(EditorTask, task))
            RefreshMasSummary(task, refreshOnComplete: false);
    }

    private async void OnEditMasProfile(object sender, RoutedEventArgs e)
    {
        if (!_isPageLoaded || EditorTask is not { } task || task.MasPlugin is null) return;
        await EditMasProfileAsync(task);
    }

    private Task EditMasProfileAsync(TaskConfig task)
    {
        OpenScriptSettings(task, "script");
        return Task.CompletedTask;
    }
}
