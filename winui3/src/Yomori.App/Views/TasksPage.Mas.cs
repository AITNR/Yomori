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

    private bool IsControllerMainMasSession(string channelId) =>
        string.IsNullOrWhiteSpace(channelId) && !ScriptRunsOnRemoteHost(channelId);

    private static (bool CanRun, string Reason, string Summary) MasExecutionState(
        MasComponents.Package component, bool remote, bool mainSession)
    {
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
        MasComponents.Package? installed, bool remote, bool mainSession, bool remoteSelection = false)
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
            lines.Add($"本次预计下载：{package.MissingBytes / 1048576d:F1} MiB；已就绪的私有运行时或组件不会重复下载。");
            if (installed is { Ready: true } && installed.Plugin.Hash != package.Plugin.Hash)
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
        var header = presentation.Title;
        var currentEnumValue = field.Kind == "enum" ? MasFieldText(current).Trim() : string.Empty;
        var unknownEnumValue = field.Kind == "enum" && currentEnumValue.Length > 0 &&
            !field.Options.Any(option =>
                string.Equals(option, currentEnumValue, StringComparison.OrdinalIgnoreCase));
        FrameworkElement input;
        Action save;
        switch (field.Kind)
        {
            case "bool":
            {
                var initial = false;
                var hasValue = current is JsonValue boolNode &&
                               boolNode.TryGetValue<bool>(out initial);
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
                save = () =>
                {
                    JsonNode? value = !hasValue && !edited ? null : JsonValue.Create(toggle.IsOn);
                    write(field, ValidateMasField(field, header, value));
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
                save = () =>
                {
                    var valueText = ((picker.SelectedItem as MasChoicePresentation)?.Value ?? string.Empty).Trim();
                    JsonNode? value = valueText.Length == 0 ? null : JsonValue.Create(valueText);
                    write(field, ValidateMasField(field, header, value));
                };
                break;
            }
            case "secret":
            {
                var box = new PasswordBox { Header = header, Password = MasFieldText(current) };
                input = box;
                save = () =>
                {
                    var value = box.Password ?? string.Empty;
                    JsonNode? node = value.Length == 0 ? null : JsonValue.Create(value);
                    write(field, ValidateMasField(field, header, node));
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
                save = () =>
                {
                    if (!TryReadMasNumber(box, out var parsed))
                    {
                        write(field, ValidateMasField(field, header, null));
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
                    write(field, ValidateMasField(field, header, value));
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
                save = () =>
                {
                    var text = (box.Text ?? string.Empty).Trim();
                    if (text.Length == 0)
                    {
                        write(field, ValidateMasField(field, header, null));
                        return;
                    }
                    JsonNode? parsed;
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
                    write(field, ValidateMasField(field, header, parsed));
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
                save = () =>
                {
                    var raw = box.Text ?? string.Empty;
                    var value = field.Kind == "path" ? raw.Trim() : raw;
                    JsonNode? node = value.Length == 0 ? null : JsonValue.Create(value);
                    write(field, ValidateMasField(field, header, node));
                };
                break;
            }
        }
        AutomationProperties.SetName(input, header);
        var helpText = unknownEnumValue
            ? $"{presentation.InternalPath}；当前原始值：{currentEnumValue}"
            : presentation.InternalPath;
        AutomationProperties.SetHelpText(input, helpText);
        return new MasFieldBinding { Field = field, Input = input, Save = save };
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

    private void RefreshMasSummary(TaskConfig? task)
    {
        if (MasSection is null) return;
        if (task is null || task.MasPlugin is null || !task.IsScriptTask)
        {
            MasSection.Visibility = Visibility.Collapsed;
            return;
        }

        MasSection.Visibility = Visibility.Visible;
        var remote = ScriptRunsOnRemoteHost(task);
        var component = remote
            ? MasComponents.FindTarget(task.MasPlugin)
            : MasComponents.Find(task.MasPlugin) ?? MasComponents.FindTarget(task.MasPlugin);
        var mainSession = IsControllerMainMasSession(task.ChannelId);
        MasPluginTitle.Text = component is null
            ? $"MAS 任务 · {task.MasPlugin}"
            : $"{component.DisplayName} · {component.ScriptType} · 受信清单版本 {component.Version} · {MasCatalog.PrivilegeLabel(component)}";
        var lines = new List<string>();
        if (component is null)
            lines.Add("当前 Yomori 构建未内置该插件的受信清单，无法安装执行；目录浏览或导入不等同于兼容。");
        else
        {
            var state = MasExecutionState(component, remote, mainSession);
            if (!remote && !component.Ready)
                lines.Add("尚未安装本版组件，请先在 MAS 插件中心安装。");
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

    private async void OnEditMasProfile(object sender, RoutedEventArgs e)
    {
        if (!_isPageLoaded || VM.SelectedTask is not { } task || task.MasPlugin is null) return;
        await EditMasProfileAsync(task);
    }

    private async Task EditMasProfileAsync(TaskConfig task)
    {
        if (App.MainWindow is not { } window || !_isPageLoaded || !VM.CanEdit || VM.IsRunning) return;
        var remote = ScriptRunsOnRemoteHost(task);
        var component = remote
            ? MasComponents.FindTarget(task.MasPlugin!)
            : MasComponents.Find(task.MasPlugin!) ?? MasComponents.FindTarget(task.MasPlugin!);
        if (component is null)
        {
            await DialogHelper.ShowMessageAsync("无法编辑 MAS 配置", "当前 Yomori 构建未内置该插件的受信清单。");
            return;
        }

        MasProfile profile;
        try
        {
            var schema = MasProfile.NormalizeSchema(component.ScriptType, component.Editor);
            var json = task.ReadMasProfileJson();
            profile = string.IsNullOrWhiteSpace(json)
                ? MasProfile.CreateDefault(component.ScriptType,
                    MasProfile.ScriptValueFromScriptPath(task.ScriptPath, schema), task.Name, schema)
                : MasProfile.Parse(json, component.ScriptType, schema);
            profile.EnsureAccount();
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.profile.open", error);
            await DialogHelper.ShowMessageAsync("无法读取 MAS 配置", "现有配置无法解密或格式无效，请重新创建 MAS 任务或恢复配置备份。");
            return;
        }
        var mainSession = IsControllerMainMasSession(task.ChannelId);
        string declarationSummary;
        try
        {
            declarationSummary = MasDeclarationSummary(component, profile, task, remote, mainSession);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            FailureLog.Write("mas.profile.declaration", error, level: FailureLog.Level.Info);
            await DialogHelper.ShowMessageAsync("无法编辑 MAS 配置", error.Message);
            return;
        }

        var errorText = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("YomoriDangerSemanticBrush"),
        };
        void ShowError(string message)
        {
            errorText.Text = message;
            errorText.Visibility = Visibility.Visible;
        }
        void ClearError()
        {
            errorText.Text = string.Empty;
            errorText.Visibility = Visibility.Collapsed;
        }

        var accountPicker = new ComboBox
        {
            Header = "选择账号",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var addAccountButton = new Button { Content = "新增账号" };
        var removeAccountButton = new Button { Content = "删除当前账号" };
        var accountButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        accountButtons.Children.Add(addAccountButton);
        accountButtons.Children.Add(removeAccountButton);

        var nameBox = new TextBox { Header = "账号名称", Text = profile.AccountName };
        var idBox = new TextBox
        {
            Header = profile.FixedPlanValue == "Fixed" ? "账号 ID（加密保存）" : "游戏账号 / 手机号（加密保存）",
            Text = profile.AccountId,
        };
        var passwordBox = new PasswordBox
        {
            Header = "密码（加密保存）",
            Password = profile.AccountPassword,
        };
        var enabledToggle = new ToggleSwitch
        {
            Header = "启用账号",
            OnContent = "启用",
            OffContent = "停用",
            IsOn = profile.AccountEnabled,
        };
        var deviceBindingHint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = ThemeBrush("YomoriDangerSemanticBrush"),
        };
        var unbindDeviceButton = new Button { Content = "解除当前账号的设备绑定" };
        var deviceBindingPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        deviceBindingPanel.Children.Add(deviceBindingHint);
        deviceBindingPanel.Children.Add(unbindDeviceButton);

        ComboBox? planPicker = null;
        StackPanel? planButtons = null;
        Button? addPlanButton = null;
        Button? removePlanButton = null;
        TextBox? plansBox = null;
        if (profile.UsesPlanMap)
        {
            planPicker = new ComboBox { Header = "使用的计划表", HorizontalAlignment = HorizontalAlignment.Stretch };
            planButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            addPlanButton = new Button { Content = "新增计划表" };
            removePlanButton = new Button { Content = "删除所选计划表" };
            planButtons.Children.Add(addPlanButton);
            planButtons.Children.Add(removePlanButton);
            plansBox = new TextBox
            {
                Header = "计划表配置（JSON）",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                MinHeight = 100,
                MaxHeight = 190,
                Text = profile.GetPlansJson(),
            };
        }

        TextBox? oneDragonBox = null;
        if (profile.SupportsBetterGiPlan)
        {
            oneDragonBox = new TextBox
            {
                Header = "一条龙计划（JSON 字符串，可留空）",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                MinHeight = 80,
                MaxHeight = 150,
                Text = profile.BetterGiPlanText,
            };
        }

        var scriptBox = new TextBox
        {
            Header = "脚本配置（JSON）",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            MinHeight = 120,
            MaxHeight = 190,
            Text = profile.GetScriptJson(),
        };
        TextBox? scriptNameBox = null;
        if (profile.Schema.HasScriptName)
        {
            scriptNameBox = new TextBox
            {
                Header = $"脚本配置名称（{profile.Schema.ScriptNamePath}）",
                Text = profile.ScriptName,
            };
        }
        var scriptFieldsHeader = new TextBlock
        {
            Text = "插件声明脚本配置（所有账号共享）",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var scriptFieldsPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        var accountFieldsHeader = new TextBlock
        {
            Text = "插件声明账号配置（当前账号专属）",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var accountFieldsPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        var scriptFieldBindings = new List<MasFieldBinding>();
        var accountFieldBindings = new List<MasFieldBinding>();
        var planFieldBindings = new List<MasFieldBinding>();
        var planFieldsHeader = new TextBlock
        {
            Text = "插件声明计划配置（所选计划表专属）",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        var planFieldsPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        const int fieldPageSize = 24;
        var scriptFieldPage = 0;
        var accountFieldPage = 0;
        var planFieldPage = 0;

        static StackPanel CreateFieldPager(out Button previous, out Button next, out TextBlock status)
        {
            status = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
            };
            previous = new Button { Content = "上一页" };
            next = new Button { Content = "下一页" };
            var pager = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Visibility = Visibility.Collapsed,
            };
            pager.Children.Add(status);
            pager.Children.Add(previous);
            pager.Children.Add(next);
            return pager;
        }

        var scriptFieldsPager = CreateFieldPager(out var scriptPreviousButton,
            out var scriptNextButton, out var scriptFieldPageText);
        var accountFieldsPager = CreateFieldPager(out var accountPreviousButton,
            out var accountNextButton, out var accountFieldPageText);
        var planFieldsPager = CreateFieldPager(out var planPreviousButton,
            out var planNextButton, out var planFieldPageText);
        int FieldPageCount(int fieldCount) => (fieldCount + fieldPageSize - 1) / fieldPageSize;
        int ClampFieldPage(int page, int fieldCount) =>
            fieldCount == 0 ? 0 : Math.Min(Math.Max(0, page), FieldPageCount(fieldCount) - 1);
        void UpdateFieldPager(StackPanel pager, Button previous, Button next, TextBlock status,
            int fieldCount, int page)
        {
            var pageCount = FieldPageCount(fieldCount);
            var paginated = pageCount > 1;
            pager.Visibility = paginated ? Visibility.Visible : Visibility.Collapsed;
            if (!paginated)
            {
                status.Text = string.Empty;
                previous.IsEnabled = false;
                next.IsEnabled = false;
                return;
            }
            status.Text = $"第 {page + 1} / {pageCount} 页 · 共 {fieldCount} 项";
            previous.IsEnabled = page > 0;
            next.IsEnabled = page + 1 < pageCount;
        }

        var updatingAccountPicker = false;
        var updatingPlanPicker = false;
        var updatingPlansJson = false;
        var plansJsonDirty = false;
        var updatingScriptJson = false;
        var scriptJsonDirty = false;
        string? loadedPlanId = null;
        void UpdateAccountButtons()
        {
            accountPicker.Header = $"选择账号（{profile.AccountCount} 个）";
            addAccountButton.IsEnabled = profile.AccountCount < MasProfile.MaxAccounts;
            removeAccountButton.IsEnabled = profile.AccountCount > 1;
        }
        string AccountLabel(string uid, int index)
        {
            var label = profile.AccountDisplayName(uid).Trim();
            return label.Length == 0 ? $"账号 {index + 1}" : $"{index + 1}. {label}";
        }
        void RefreshAccountPicker(string? preferred = null)
        {
            updatingAccountPicker = true;
            try
            {
                var selected = preferred ?? profile.SelectedAccountId;
                var items = new List<ComboBoxItem>();
                var ids = profile.AccountIds;
                for (var index = 0; index < ids.Count; index++)
                {
                    var uid = ids[index];
                    items.Add(new ComboBoxItem { Content = AccountLabel(uid, index), Tag = uid });
                }
                accountPicker.ItemsSource = items;
                accountPicker.SelectedItem = items.FirstOrDefault(item =>
                    string.Equals(item.Tag as string, selected, StringComparison.Ordinal)) ?? items.FirstOrDefault();
                UpdateAccountButtons();
            }
            finally
            {
                updatingAccountPicker = false;
            }
        }
        void RefreshPlanPicker(string? preferred = null)
        {
            if (planPicker is null) return;
            updatingPlanPicker = true;
            try
            {
                var selectedTag = (planPicker.SelectedItem as ComboBoxItem)?.Tag as string;
                var previous = preferred ?? selectedTag ?? profile.AccountPlanId;
                var items = new List<ComboBoxItem>
                {
                    new() { Content = profile.FixedPlanValue == "Fixed" ? "固定配置" : "不使用计划表", Tag = profile.FixedPlanValue },
                };
                foreach (var uid in profile.PlanIds)
                    items.Add(new ComboBoxItem { Content = profile.PlanName(uid), Tag = uid });
                planPicker.ItemsSource = items;
                planPicker.SelectedItem = items.FirstOrDefault(item =>
                    string.Equals(item.Tag as string, previous, StringComparison.Ordinal)) ?? items[0];
            }
            finally
            {
                updatingPlanPicker = false;
            }
        }
        void RefreshPlanPickerAfterPlanEdit()
        {
            var selected = (planPicker?.SelectedItem as ComboBoxItem)?.Tag as string;
            var preferred = !string.IsNullOrEmpty(selected) &&
                            (selected == profile.FixedPlanValue || profile.PlanIds.Contains(selected))
                ? selected
                : profile.AccountPlanId;
            RefreshPlanPicker(preferred);
        }
        void UpdateDeviceBindingState()
        {
            var fields = MasAccountDeviceBindings(profile.User);
            if (fields.Length == 0)
            {
                deviceBindingPanel.Visibility = Visibility.Collapsed;
                deviceBindingHint.Text = string.Empty;
                return;
            }
            deviceBindingPanel.Visibility = Visibility.Visible;
            var fieldList = string.Join("、", fields);
            deviceBindingHint.Text = enabledToggle.IsOn
                ? $"当前宿主不支持由 MAS 接管游戏与模拟器设备；当前账号仍保存了绑定字段：{fieldList}（位于 game 或 Game 组）。请解除绑定或停用账号后再保存。"
                : $"当前账号已停用，保存或加入队列时不会因这些 game/device 绑定字段（{fieldList}）被拦截；如要启用该账号，请先解除绑定。";
        }
        void LoadCurrentAccount()
        {
            nameBox.Text = profile.AccountName;
            idBox.Text = profile.AccountId;
            passwordBox.Password = profile.AccountPassword;
            enabledToggle.IsOn = profile.AccountEnabled;
            UpdateDeviceBindingState();
            if (oneDragonBox is not null) oneDragonBox.Text = profile.BetterGiPlanText;
            RefreshPlanPicker(profile.AccountPlanId);
            LoadAccountFields(resetPage: true);
            LoadPlanFields(resetPage: true);
        }
        void LoadScriptFields(bool resetPage = false)
        {
            var fields = profile.AvailableScriptFields;
            if (resetPage) scriptFieldPage = 0;
            scriptFieldPage = ClampFieldPage(scriptFieldPage, fields.Count);
            scriptFieldBindings.Clear();
            scriptFieldsPanel.Children.Clear();
            if (fields.Count > 0)
            {
                var pageFields = fields.Skip(scriptFieldPage * fieldPageSize).Take(fieldPageSize);
                var groupOrdinals = MasEditorLocalization.BuildGenericGroupOrdinals(fields, component.Module);
                AddMasFieldControls(scriptFieldsPanel, scriptFieldBindings, pageFields,
                    field => profile.GetConfigValue(field.Section, field.Group, field.Field),
                    (field, value) => profile.SetConfigValue(field.Section, field.Group, field.Field, value),
                    component.Module, groupOrdinals);
            }
            var visible = fields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            scriptFieldsHeader.Visibility = scriptFieldsPanel.Visibility = visible;
            UpdateFieldPager(scriptFieldsPager, scriptPreviousButton, scriptNextButton, scriptFieldPageText,
                fields.Count, scriptFieldPage);
        }
        void LoadAccountFields(bool resetPage = false)
        {
            var fields = profile.AvailableAccountFields;
            if (resetPage) accountFieldPage = 0;
            accountFieldPage = ClampFieldPage(accountFieldPage, fields.Count);
            accountFieldBindings.Clear();
            accountFieldsPanel.Children.Clear();
            if (fields.Count > 0)
            {
                var pageFields = fields.Skip(accountFieldPage * fieldPageSize).Take(fieldPageSize);
                var groupOrdinals = MasEditorLocalization.BuildGenericGroupOrdinals(fields, component.Module);
                AddMasFieldControls(accountFieldsPanel, accountFieldBindings, pageFields,
                    field => profile.GetConfigValue(field.Section, field.Group, field.Field),
                    (field, value) => profile.SetConfigValue(field.Section, field.Group, field.Field, value),
                    component.Module, groupOrdinals);
            }
            var visible = fields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            accountFieldsHeader.Visibility = accountFieldsPanel.Visibility = visible;
            UpdateFieldPager(accountFieldsPager, accountPreviousButton, accountNextButton, accountFieldPageText,
                fields.Count, accountFieldPage);
        }
        string? SelectedPlanId()
        {
            var key = (planPicker?.SelectedItem as ComboBoxItem)?.Tag as string;
            return key is not null && key != profile.FixedPlanValue && profile.PlanIds.Contains(key) ? key : null;
        }
        void LoadPlanFields(bool resetPage = false)
        {
            loadedPlanId = SelectedPlanId();
            IReadOnlyList<MasConfigField> fields = loadedPlanId is null
                ? Array.Empty<MasConfigField>()
                : profile.AvailablePlanFields(loadedPlanId);
            if (resetPage) planFieldPage = 0;
            planFieldPage = ClampFieldPage(planFieldPage, fields.Count);
            planFieldBindings.Clear();
            planFieldsPanel.Children.Clear();
            if (loadedPlanId is { } planUid && fields.Count > 0)
            {
                var pageFields = fields.Skip(planFieldPage * fieldPageSize).Take(fieldPageSize);
                var groupOrdinals = MasEditorLocalization.BuildGenericGroupOrdinals(fields, component.Module);
                AddMasFieldControls(planFieldsPanel, planFieldBindings, pageFields,
                    field => profile.GetPlanConfigValue(planUid, field.Group, field.Field),
                    (field, value) => profile.SetPlanConfigValue(planUid, field.Group, field.Field, value),
                    component.Module, groupOrdinals);
            }
            var visible = loadedPlanId is not null && fields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            planFieldsHeader.Visibility = planFieldsPanel.Visibility = visible;
            UpdateFieldPager(planFieldsPager, planPreviousButton, planNextButton, planFieldPageText,
                fields.Count, planFieldPage);
        }
        void FlushScriptFields()
        {
            foreach (var binding in scriptFieldBindings) binding.Save();
        }
        void FlushAccountFields()
        {
            foreach (var binding in accountFieldBindings) binding.Save();
        }
        void FlushDeclaredFields()
        {
            FlushScriptFields();
            FlushAccountFields();
        }
        void FlushPlanFields()
        {
            foreach (var binding in planFieldBindings) binding.Save();
        }
        void SyncPlansEditorFromProfile()
        {
            if (plansBox is null || plansJsonDirty || updatingPlansJson) return;
            var text = profile.GetPlansJson();
            if (string.Equals(plansBox.Text, text, StringComparison.Ordinal)) return;
            updatingPlansJson = true;
            try
            {
                plansBox.Text = text;
            }
            finally
            {
                updatingPlansJson = false;
            }
        }
        void ApplyPlansEditor()
        {
            if (plansBox is null || !plansJsonDirty) return;
            profile.SetPlansJson(plansBox.Text);
            plansJsonDirty = false;
            RefreshPlanPickerAfterPlanEdit();
            LoadPlanFields(resetPage: true);
        }
        void SyncScriptEditorFromProfile()
        {
            if (scriptJsonDirty || updatingScriptJson) return;
            var text = profile.GetScriptJson();
            if (string.Equals(scriptBox.Text, text, StringComparison.Ordinal)) return;
            updatingScriptJson = true;
            try
            {
                scriptBox.Text = text;
            }
            finally
            {
                updatingScriptJson = false;
            }
        }
        void ApplyScriptEditor()
        {
            if (!scriptJsonDirty) return;
            profile.SetScriptJson(scriptBox.Text);
            scriptJsonDirty = false;
            scriptFieldBindings.Clear();
            scriptFieldsPanel.Children.Clear();
            scriptFieldsHeader.Visibility = scriptFieldsPanel.Visibility = Visibility.Collapsed;
            scriptFieldsPager.Visibility = Visibility.Collapsed;
            LoadScriptFields();
        }
        void FlushPlans()
        {
            if (plansBox is null) return;
            if (plansJsonDirty)
            {
                ApplyPlansEditor();
                return;
            }
            FlushPlanFields();
            SyncPlansEditorFromProfile();
        }
        void FlushEditors()
        {
            if (scriptJsonDirty) ApplyScriptEditor();
            else SyncScriptEditorFromProfile();
        }
        void FlushAccountForm()
        {
            profile.AccountName = nameBox.Text.Trim();
            if (profile.HasAccountId) profile.AccountId = idBox.Text.Trim();
            if (profile.UsesPassword) profile.AccountPassword = passwordBox.Password;
            profile.AccountEnabled = enabledToggle.IsOn;
            if (oneDragonBox is not null) profile.BetterGiPlanText = oneDragonBox.Text;
            if (planPicker is not null)
            {
                var key = (planPicker.SelectedItem as ComboBoxItem)?.Tag as string ?? profile.FixedPlanValue;
                if (key != profile.FixedPlanValue && !profile.PlanIds.Contains(key))
                    throw new InvalidDataException("所选计划表不在计划配置中，请重新选择或新增计划表。");
                profile.AccountPlanId = key;
            }
        }
        void FlushAll()
        {
            FlushPlans();
            FlushEditors();
            FlushAccountForm();
            FlushDeclaredFields();
        }
        void NavigateScriptFields(int delta)
        {
            if (scriptFieldPage + delta < 0) return;
            var previous = scriptFieldPage;
            try
            {
                if (scriptJsonDirty)
                {
                    scriptFieldPage += delta;
                    ApplyScriptEditor();
                    ClearError();
                    return;
                }
                FlushScriptFields();
                scriptFieldPage += delta;
                LoadScriptFields();
                SyncScriptEditorFromProfile();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                scriptFieldPage = previous;
                FailureLog.Write("mas.profile.script-page", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                scriptFieldPage = previous;
                FailureLog.Write("mas.profile.script-page", error);
                ShowError("切换脚本字段页失败，请检查当前填写内容后重试。");
            }
        }
        void NavigateAccountFields(int delta)
        {
            if (accountFieldPage + delta < 0) return;
            var previous = accountFieldPage;
            try
            {
                FlushAccountFields();
                accountFieldPage += delta;
                LoadAccountFields();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                accountFieldPage = previous;
                FailureLog.Write("mas.profile.account-page", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                accountFieldPage = previous;
                FailureLog.Write("mas.profile.account-page", error);
                ShowError("切换账号字段页失败，请检查当前填写内容后重试。");
            }
        }
        void NavigatePlanFields(int delta)
        {
            if (planFieldPage + delta < 0) return;
            var previous = planFieldPage;
            try
            {
                if (plansJsonDirty)
                {
                    ApplyPlansEditor();
                    ClearError();
                    return;
                }
                FlushPlanFields();
                SyncPlansEditorFromProfile();
                planFieldPage += delta;
                LoadPlanFields();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                planFieldPage = previous;
                FailureLog.Write("mas.profile.plan-page", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                planFieldPage = previous;
                FailureLog.Write("mas.profile.plan-page", error);
                ShowError("切换计划字段页失败，请检查当前填写内容后重试。");
            }
        }
        scriptPreviousButton.Click += (_, _) => NavigateScriptFields(-1);
        scriptNextButton.Click += (_, _) => NavigateScriptFields(1);
        accountPreviousButton.Click += (_, _) => NavigateAccountFields(-1);
        accountNextButton.Click += (_, _) => NavigateAccountFields(1);
        planPreviousButton.Click += (_, _) => NavigatePlanFields(-1);
        planNextButton.Click += (_, _) => NavigatePlanFields(1);
        enabledToggle.Toggled += (_, _) => UpdateDeviceBindingState();
        unbindDeviceButton.Click += (_, _) =>
        {
            try
            {
                FlushAll();
                ClearError();
                if (MasRemoveAccountDeviceBindings(profile.User)) LoadCurrentAccount();
                else UpdateDeviceBindingState();
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.profile.device-binding-remove", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.device-binding-remove", error);
                ShowError("解除设备绑定失败，请检查当前填写内容后重试。");
            }
        };

        accountPicker.SelectionChanged += (_, _) =>
        {
            if (updatingAccountPicker) return;
            var uid = (accountPicker.SelectedItem as ComboBoxItem)?.Tag as string;
            if (string.IsNullOrEmpty(uid) || string.Equals(uid, profile.SelectedAccountId, StringComparison.Ordinal))
                return;
            var previous = profile.SelectedAccountId;
            try
            {
                FlushAll();
                profile.SelectAccount(uid);
                RefreshAccountPicker(uid);
                LoadCurrentAccount();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.profile.account-select", error, level: FailureLog.Level.Info);
                RefreshAccountPicker(previous);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.account-select", error);
                RefreshAccountPicker(previous);
                ShowError("切换账号失败，请检查当前填写内容后重试。");
            }
        };
        addAccountButton.Click += (_, _) =>
        {
            try
            {
                FlushAll();
                var uid = profile.AddAccount();
                RefreshAccountPicker(uid);
                LoadCurrentAccount();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.profile.account-add", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.account-add", error);
                ShowError("新增账号失败，请检查当前填写内容后重试。");
            }
        };
        removeAccountButton.Click += (_, _) =>
        {
            if (profile.AccountCount <= 1)
            {
                ShowError("至少保留一个账号。");
                return;
            }
            try
            {
                FlushAll();
                if (!profile.RemoveAccount(profile.SelectedAccountId))
                    throw new InvalidDataException("当前账号不存在，无法删除。");
                RefreshAccountPicker(profile.SelectedAccountId);
                LoadCurrentAccount();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.profile.account-remove", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.account-remove", error);
                ShowError("删除账号失败，请检查当前填写内容后重试。");
            }
        };
        if (planPicker is { } plansPicker && plansBox is { } plansJson && addPlanButton is not null &&
            removePlanButton is not null)
        {
            plansPicker.SelectionChanged += (_, _) =>
            {
                if (updatingPlanPicker) return;
                var previous = loadedPlanId;
                try
                {
                    if (plansJsonDirty)
                    {
                        ApplyPlansEditor();
                        ClearError();
                        return;
                    }
                    FlushPlanFields();
                    SyncPlansEditorFromProfile();
                    LoadPlanFields(resetPage: true);
                    ClearError();
                }
                catch (InvalidDataException error)
                {
                    FailureLog.Write("mas.profile.plan-select", error, level: FailureLog.Level.Info);
                    RefreshPlanPicker(previous ?? profile.AccountPlanId);
                    LoadPlanFields(resetPage: true);
                    ShowError(error.Message);
                }
                catch (Exception error)
                {
                    FailureLog.Write("mas.profile.plan-select", error);
                    RefreshPlanPicker(previous ?? profile.AccountPlanId);
                    LoadPlanFields(resetPage: true);
                    ShowError("切换计划表失败，请检查当前填写内容后重试。");
                }
            };
            plansJson.TextChanged += (_, _) =>
            {
                if (!updatingPlansJson) plansJsonDirty = true;
            };
            plansJson.GotFocus += (_, _) =>
            {
                if (plansJsonDirty) return;
                try
                {
                    FlushPlanFields();
                    SyncPlansEditorFromProfile();
                }
                catch (InvalidDataException error)
                {
                    FailureLog.Write("mas.profile.plans-focus", error, level: FailureLog.Level.Info);
                    ShowError(error.Message);
                }
            };
            plansJson.LostFocus += (_, _) =>
            {
                try
                {
                    ApplyPlansEditor();
                    ClearError();
                }
                catch (InvalidDataException error)
                {
                    FailureLog.Write("mas.profile.plans-input", error, level: FailureLog.Level.Info);
                    ShowError(error.Message);
                }
            };
            addPlanButton.Click += (_, _) =>
            {
                try
                {
                    if (plansJsonDirty) ApplyPlansEditor();
                    else
                    {
                        FlushPlanFields();
                        SyncPlansEditorFromProfile();
                    }
                    var uid = profile.AddPlan();
                    SyncPlansEditorFromProfile();
                    RefreshPlanPicker(uid);
                    LoadPlanFields(resetPage: true);
                    ClearError();
                }
                catch (InvalidDataException error)
                {
                    FailureLog.Write("mas.profile.plan-add", error, level: FailureLog.Level.Info);
                    ShowError(error.Message);
                }
            };
            removePlanButton.Click += (_, _) =>
            {
                try
                {
                    if (plansJsonDirty) ApplyPlansEditor();
                    else
                    {
                        FlushPlanFields();
                        SyncPlansEditorFromProfile();
                    }
                    var selected = SelectedPlanId();
                    if (selected is null)
                    {
                        ShowError("请先选择要删除的计划表。");
                        return;
                    }
                    if (!profile.RemovePlan(selected))
                    {
                        ShowError("所选计划表不存在，请先保存当前 JSON 中的计划表。");
                        return;
                    }
                    SyncPlansEditorFromProfile();
                    RefreshPlanPicker(profile.AccountPlanId);
                    LoadPlanFields(resetPage: true);
                    ClearError();
                }
                catch (InvalidDataException error)
                {
                    FailureLog.Write("mas.profile.plan-remove", error, level: FailureLog.Level.Info);
                    ShowError(error.Message);
                }
            };
        }

        scriptBox.TextChanged += (_, _) =>
        {
            if (!updatingScriptJson) scriptJsonDirty = true;
        };
        scriptBox.GotFocus += (_, _) =>
        {
            if (scriptJsonDirty) return;
            try
            {
                FlushScriptFields();
                SyncScriptEditorFromProfile();
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.profile.script-focus", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
        };
        scriptBox.LostFocus += (_, _) =>
        {
            try
            {
                ApplyScriptEditor();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.profile.script-input", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
        };

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(accountPicker);
        content.Children.Add(accountButtons);
        content.Children.Add(new TextBlock
        {
            Text = "多个账号共享脚本配置与计划表，每个账号独立保存名称、ID、密码、启用状态和所选计划；新增、切换或删除前会校验当前表单。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
        });
        content.Children.Add(new TextBlock
        {
            Text = declarationSummary,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontSize = 12,
            Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
        });
        content.Children.Add(nameBox);
        if (profile.HasAccountId) content.Children.Add(idBox);
        if (profile.UsesPassword) content.Children.Add(passwordBox);
        content.Children.Add(enabledToggle);
        content.Children.Add(deviceBindingPanel);
        content.Children.Add(accountFieldsHeader);
        content.Children.Add(accountFieldsPanel);
        content.Children.Add(accountFieldsPager);
        if (planPicker is not null)
        {
            content.Children.Add(planPicker);
            content.Children.Add(new TextBlock
            {
                Text = "所选计划表的声明字段与下方计划 JSON 共用同一份计划配置；切换计划或账号前会自动保存，未声明的已有字段保留，不会写入账号。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
            });
        }
        if (planButtons is not null) content.Children.Add(planButtons);
        content.Children.Add(planFieldsHeader);
        content.Children.Add(planFieldsPanel);
        content.Children.Add(planFieldsPager);
        if (oneDragonBox is not null) content.Children.Add(oneDragonBox);
        if (plansBox is not null)
        {
            content.Children.Add(new Expander
            {
                Header = "计划表配置（JSON，由所有账号共享）",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false,
                Content = plansBox,
            });
        }
        if (scriptNameBox is not null) content.Children.Add(scriptNameBox);
        content.Children.Add(scriptFieldsHeader);
        content.Children.Add(scriptFieldsPanel);
        content.Children.Add(scriptFieldsPager);
        content.Children.Add(new Expander
        {
            Header = "脚本配置（JSON，由所有账号共享）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = false,
            Content = scriptBox,
        });
        if (profile.Schema.HasScriptRoot)
        {
            var rootField = $"{profile.Schema.ScriptRootGroup}.{profile.Schema.ScriptRootField}";
            var rootTarget = profile.Schema.ScriptRootIsFile ? "任务脚本程序完整路径" : "任务脚本目录";
            var syncHint = string.Equals(profile.ScriptType, "OkNte", StringComparison.OrdinalIgnoreCase)
                ? $"保存时会按所选脚本路径写入脚本配置 {rootField}（完整程序路径），并同步所在目录到 Info.RootPath。表单中的声明字段优先于 JSON 中的同名字段，其余插件字段仍可在 JSON 中编辑。"
                : $"保存时会把{rootTarget}写入脚本配置 {rootField}。表单中的声明字段优先于 JSON 中的同名字段，其余插件字段仍可在 JSON 中编辑。";
            content.Children.Add(new TextBlock
            {
                Text = syncHint,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = "全部账号与计划整体经当前 Windows 账户的 DPAPI 加密保存到任务配置，不会修改旧版 yomori-mas.json，也不写入日志。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
        });
        content.Children.Add(errorText);

        RefreshAccountPicker(profile.SelectedAccountId);
        try
        {
            LoadScriptFields(resetPage: true);
            LoadCurrentAccount();
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            FailureLog.Write("mas.profile.load-fields", error, level: FailureLog.Level.Info);
            ShowError(error.Message);
        }

        var width = Math.Clamp(XamlRoot is { } root ? root.Size.Width - 96 : 560, 280, 620);
        content.Width = width;
        var scroll = new ScrollViewer
        {
            Content = content,
            MaxHeight = Math.Clamp(XamlRoot is { } bounds ? bounds.Size.Height - 230 : 460, 240, 560),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var dialog = new ContentDialog
        {
            Title = $"编辑 {component.DisplayName} 账号、配置与计划",
            Content = scroll,
            PrimaryButtonText = "保存加密配置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 700d;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            try
            {
                FlushAll();
                if (scriptNameBox is not null) profile.ScriptName = scriptNameBox.Text.Trim();
                profile.SetScriptRootPath(MasProfile.ScriptValueFromScriptPath(task.ScriptPath, profile.Schema) ?? string.Empty);
                var json = profile.ToJson();
                var validated = MasProfile.Parse(MasProfile.ValidateJson(json), component.ScriptType, profile.Schema);
                var boundAccounts = MasUnsupportedDeviceAccounts(validated);
                if (boundAccounts.Count > 0) throw new InvalidDataException(MasUnsupportedDeviceMessage(boundAccounts));
                var previous = task.MasProfileJson;
                task.SetMasProfileJson(json);
                RecordUndo("mas-profile", _ =>
                {
                    task.MasProfileJson = previous;
                    return true;
                });
                args.Cancel = false;
            }
            catch (Exception error) when (error is InvalidDataException)
            {
                FailureLog.Write("mas.profile.validate", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.save", error);
                ShowError("保存失败，请检查填写内容后重试。");
            }
        };

        var result = await DialogHelper.ShowAsync(dialog);
        if (!await DialogHelper.ToUiThreadAsync(window) || !_isPageLoaded) return;
        if (result == ContentDialogResult.Primary)
        {
            VM.AppendLog($"[MAS] 已更新本任务的加密账号、声明配置与计划（{profile.AccountCount} 个账号）。");
            RefreshMasSummary(VM.SelectedTask);
        }
        else
        {
            RefreshMasSummary(VM.SelectedTask);
        }
    }
}
