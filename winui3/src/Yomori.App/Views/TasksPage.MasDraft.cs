using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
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
    private MasEditorSession? _masDraft;

    private bool HasMasDraft => _masDraft is not null;

    private static string NormalizeMasGroup(string? group) => group?.Trim().ToLowerInvariant() switch
    {
        "account" => "account",
        "plan" => "plan",
        _ => "script",
    };

    private void ShowMasHostMessage(string title, string message)
    {
        if (MasGroupHost is null) return;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
        });
        MasGroupHost.Content = panel;
    }

    private void SetMasGroupContent(MasEditorSession session, UIElement content)
    {
        if (!ReferenceEquals(_masDraft, session) || MasGroupHost is null) return;
        MasGroupHost.Content = content;
    }

    private void ClearMasDraft(MasEditorSession session)
    {
        if (!ReferenceEquals(_masDraft, session)) return;
        _masDraft = null;
        if (MasGroupHost is not null) MasGroupHost.Content = null;
    }

    private async Task ShowMasGroupAsync(TaskConfig task, string group)
    {
        group = NormalizeMasGroup(group);
        if (MasGroupHost is null || !_isPageLoaded) return;
        if (_masDraft is { } existing && !existing.Matches(task))
        {
            if (!await ConfirmMasDraftLeaveAsync()) return;
        }
        if (task.MasPlugin is null || !task.IsScriptTask)
        {
            ShowMasHostMessage("无法编辑 MAS 配置", "当前任务不是可编辑的 MAS 脚本任务。");
            return;
        }
        if (!IsSettingsTarget(task))
        {
            if (_masDraft is { } stale)
            {
                stale.ShowError("当前任务、通道或页面状态已变化，不能继续修改此草稿。");
                SetMasGroupContent(stale, stale.PanelForGroup(stale.CurrentGroup));
            }
            else
            {
                ShowMasHostMessage("任务或通道已切换", "请返回编排重新选择当前任务，再打开脚本设置。");
            }
            return;
        }
        if (!VM.CanEdit || VM.IsRunning)
        {
            if (_masDraft is { } blocked && ReferenceEquals(blocked.Target, task))
            {
                blocked.ShowError(VM.IsRunning ? "任务执行中，不能继续编辑 MAS 配置。" : "当前状态不可编辑 MAS 配置。");
                SetMasGroupContent(blocked, blocked.PanelForGroup(blocked.CurrentGroup));
            }
            else
            {
                ShowMasHostMessage("暂不能编辑 MAS 配置",
                    VM.IsRunning ? "任务执行中，请先停止或等待完成后重试。" : "当前配置不可编辑。");
            }
            return;
        }
        if (_masDraft is { } same && ReferenceEquals(same.Target, task))
        {
            if (!await same.ShowGroupAsync(group) &&
                ReferenceEquals(_masDraft, same) && IsSettingsTarget(task) &&
                !string.Equals(_settingsGroup, same.CurrentGroup, StringComparison.Ordinal))
            {
                _settingsGroup = same.CurrentGroup;
                SyncSettingsSections(task);
            }
            return;
        }

        var pluginName = task.MasPlugin!;
        var remote = ScriptRunsOnRemoteHost(task);
        var component = MasPluginResolver.IsCommunity(task)
            ? MasPluginResolver.Resolve(task, remote)
            : (!remote ? MasComponents.GetDisplayStatus(pluginName)?.Installed : null)
                ?? MasComponents.FindTarget(pluginName);
        if (component is null)
        {
            ShowMasHostMessage(MasPluginResolver.IsCommunity(task) ? "社区 MAS 插件不可用" : "MAS 组件缺失",
                MasPluginResolver.IsCommunity(task)
                    ? "社区插件仅支持在本机执行；若插件已安装但仍缺失，请按同一版本在 MAS 插件中心重新安装。原任务配置和凭据保持不变。"
                    : $"当前 Yomori 构建未内置插件「{pluginName}」的受信组件，无法编辑账号、脚本与计划。" +
                      "请返回总览，进入「Yomori 管理」→「MAS 插件中心」查看或安装对应组件。");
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
            ShowMasHostMessage("无法读取 MAS 配置",
                "现有配置无法解密或格式无效，已停止加载以避免覆盖原配置。请恢复配置备份或重新创建 MAS 任务。");
            return;
        }

        try
        {
            _ = MasDeclarationSummary(component, profile, task, remote, IsControllerMainMasSession(task.ChannelId));
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            FailureLog.Write("mas.profile.declaration", error, level: FailureLog.Level.Info);
            ShowMasHostMessage("无法编辑 MAS 配置", error.Message);
            return;
        }

        MasEditorSession created;
        try
        {
            created = new MasEditorSession(this, task, component, profile, task.MasProfileJson ?? string.Empty);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.profile.editor-init", error);
            ShowMasHostMessage("无法打开 MAS 编辑字段", "插件声明或现有配置字段无法加载，已保留原配置未改动。");
            return;
        }
        _masDraft = created;
        if (!await created.ShowGroupAsync(group)) ClearMasDraft(created);
    }

    internal async Task<bool> ConfirmMasDraftLeaveAsync()
    {
        if (_masDraft is not { } session) return true;
        if (!session.HasPendingChanges())
        {
            ClearMasDraft(session);
            return true;
        }

        var dialog = new ContentDialog
        {
            Title = "保存 MAS 配置修改？",
            Content = "当前任务的账号、脚本或计划配置尚未保存。请选择保存、放弃或继续编辑。",
            PrimaryButtonText = "保存",
            SecondaryButtonText = "放弃",
            CloseButtonText = "继续编辑",
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await DialogHelper.ShowAsync(dialog);
        if (!ReferenceEquals(_masDraft, session)) return false;
        if (result == ContentDialogResult.Primary)
        {
            if (!await SaveMasDraftInternalAsync(allowUnchanged: false, persistToDisk: true)) return false;
            if (!ReferenceEquals(_masDraft, session)) return false;
            ClearMasDraft(session);
            return true;
        }
        if (result == ContentDialogResult.Secondary)
        {
            ClearMasDraft(session);
            return true;
        }
        return false;
    }

    private bool CanWriteMasDraft(MasEditorSession session) =>
        _isPageLoaded && App.MainWindow is not null && VM.CanEdit && !VM.IsRunning &&
        ReferenceEquals(_masDraft, session) && IsSettingsTarget(session.Target) && session.Matches(session.Target);

    private Task<bool> SaveMasDraftAsync() =>
        SaveMasDraftInternalAsync(allowUnchanged: false, persistToDisk: true);

    private async Task SaveMasDraftFromEditorAsync()
    {
        await SaveMasDraftInternalAsync(allowUnchanged: true, persistToDisk: true);
    }

    private async Task<bool> SaveMasDraftInternalAsync(bool allowUnchanged, bool persistToDisk)
    {
        if (_masDraft is not { } session) return true;
        if (!CanWriteMasDraft(session))
        {
            session.ShowError(VM.IsRunning
                ? "任务执行中，不能保存 MAS 配置。"
                : "当前任务、通道或页面状态已变化，已禁止写回 MAS 配置。");
            return false;
        }

        var hasPendingChanges = session.HasPendingChanges();
        var hasEncryptedProfile = session.Target.MasProfileJson is not null;
        if (!hasPendingChanges && !(allowUnchanged && !hasEncryptedProfile))
        {
            if (persistToDisk) session.SetSaveStatus("配置未改动，无需保存。");
            return true;
        }

        try
        {
            if (!await session.PrepareForCommitAsync()) return false;
            if (!CanWriteMasDraft(session))
            {
                session.ShowError("任务状态或当前配置已变化，未写回 MAS 配置。");
                return false;
            }

            session.CommitAll();
            session.ApplyScriptRoot();
            var json = session.Profile.ToJson();
            var validated = MasProfile.Parse(MasProfile.ValidateJson(json), session.Component.ScriptType, session.Profile.Schema);
            var boundAccounts = MasUnsupportedDeviceAccounts(validated);
            if (boundAccounts.Count > 0) throw new InvalidDataException(MasUnsupportedDeviceMessage(boundAccounts));

            if (session.Target.MasProfileJson is not null && !session.IsDirty)
            {
                session.SetSaveStatus("配置未改动，无需保存。");
                return true;
            }

            if (!CanWriteMasDraft(session))
            {
                session.ShowError("任务或通道在保存前已切换，未写回 MAS 配置。");
                return false;
            }

            var targetTask = session.Target;
            var previousProfile = targetTask.MasProfileJson;
            targetTask.SetMasProfileJson(json);
            if (persistToDisk)
            {
                try
                {
                    if (LibraryOwner is not null ? !LibraryOwner.PersistDraft() : !VM.SaveConfig())
                    {
                        targetTask.MasProfileJson = previousProfile;
                        session.ShowError("写入磁盘失败，已恢复任务原值；草稿仍保留，请检查后重试。");
                        return false;
                    }
                }
                catch (Exception error)
                {
                    targetTask.MasProfileJson = previousProfile;
                    FailureLog.Write("mas.profile.persist", error);
                    session.ShowError("写入磁盘时发生异常，已恢复任务原值；草稿仍保留，请检查后重试。");
                    return false;
                }
            }
            RecordUndo("mas-profile", _ =>
            {
                targetTask.MasProfileJson = previousProfile;
                return true;
            });
            session.MarkSaved(json);
            if (IsSettingsTarget(targetTask))
            {
                session.SetSaveStatus(persistToDisk
                    ? $"已加密写回任务并保存到磁盘 {DateTime.Now:HH:mm:ss}"
                    : "已加密写回任务配置。");
                VM.AppendLog($"[MAS] 已更新本任务的加密账号、声明配置与计划（{session.Profile.AccountCount} 个账号）。");
                RefreshMasSummary(EditorTask);
            }
            return true;
        }
        catch (InvalidDataException error)
        {
            FailureLog.Write("mas.profile.validate", error, level: FailureLog.Level.Info);
            session.ShowError(error.Message);
            return false;
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.profile.save", error);
            session.ShowError("保存失败，请检查填写内容后重试。");
            return false;
        }
    }

    private (bool HasPlan, string Script, string Account, string Plan) GetMasCardSummary(TaskConfig task)
    {
        if (task.MasPlugin is null || !task.IsScriptTask)
            return (false, "不适用", "不适用", string.Empty);
        var remote = ScriptRunsOnRemoteHost(task);
        var pluginName = task.MasPlugin!;
        var component = MasPluginResolver.IsCommunity(task)
            ? MasPluginResolver.Resolve(task, remote)
            : (!remote ? MasComponents.GetDisplayStatus(pluginName)?.Installed : null)
                ?? MasComponents.FindTarget(pluginName);
        if (component is null)
            return (false, "组件缺失", MasPluginResolver.IsCommunity(task)
                ? "请按同一版本在 MAS 插件中心重新安装社区插件" : "请在 Yomori 管理 → MAS 插件中心查看", string.Empty);

        MasEditorSchema schema;
        try
        {
            schema = MasProfile.NormalizeSchema(component.ScriptType, component.Editor);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.card-summary.schema", error, level: FailureLog.Level.Info);
            return (false, "配置无法读取", "配置无法读取", string.Empty);
        }

        var hasPlan = schema.HasPlanMap || schema.HasPlanJson;
        try
        {
            var json = task.ReadMasProfileJson();
            if (string.IsNullOrWhiteSpace(json))
                return (hasPlan, "未配置", "未配置", hasPlan ? "未配置" : string.Empty);
            var profile = MasProfile.Parse(json, component.ScriptType, schema);
            var account = profile.AccountCount == 0 ? "未配置" : $"{profile.AccountCount} 个账号";
            string plan;
            if (profile.UsesPlanMap)
                plan = profile.PlanIds.Count == 0 ? "未配置共享计划" : $"{profile.PlanIds.Count} 个共享计划";
            else if (profile.SupportsBetterGiPlan)
                plan = string.IsNullOrWhiteSpace(profile.BetterGiPlanText) ? "未配置一条龙计划" : "一条龙计划已配置";
            else
                plan = string.Empty;
            return (hasPlan, "已配置", account, plan);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.card-summary", error, level: FailureLog.Level.Info);
            return (hasPlan, "配置无法读取", "配置无法读取", hasPlan ? "配置无法读取" : string.Empty);
        }
    }

    private static List<string> MasAccountsUsingPlan(MasProfile profile, string planUid)
    {
        var result = new List<string>();
        var previous = profile.SelectedAccountId;
        try
        {
            var ids = profile.AccountIds;
            for (var index = 0; index < ids.Count; index++)
            {
                var uid = ids[index];
                if (!profile.SelectAccount(uid)) continue;
                if (!string.Equals(profile.AccountPlanId, planUid, StringComparison.Ordinal)) continue;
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

    private sealed class MasEditorSession
    {
        private const int FieldPageSize = 24;
        private const string ScriptGroup = "script";
        private const string AccountGroup = "account";
        private const string PlanGroup = "plan";

        private enum MasConflictChoice
        {
            Cancel,
            KeepForm,
            KeepJson,
        }

        private readonly TasksPage _owner;
        private readonly string _pluginName;
        private readonly string _scriptPath;
        private string _storedProfileJson;
        private string _baselineFingerprint;

        private readonly Dictionary<string, StackPanel> _groups = new(StringComparer.Ordinal);
        private readonly List<TextBlock> _errorTexts = new();
        private readonly List<TextBlock> _saveStatusTexts = new();

        private readonly ComboBox _accountPicker;
        private readonly Button _addAccountButton;
        private readonly Button _removeAccountButton;
        private readonly StackPanel _accountButtons;
        private readonly TextBox _nameBox;
        private readonly TextBox _idBox;
        private readonly PasswordBox _passwordBox;
        private readonly ToggleSwitch _enabledToggle;
        private readonly TextBlock _deviceBindingHint;
        private readonly Button _unbindDeviceButton;
        private readonly StackPanel _deviceBindingPanel;
        private readonly ComboBox? _accountPlanPicker;
        private readonly ComboBox? _planAccountPicker;
        private readonly ComboBox? _planEditorPicker;
        private readonly TextBlock _planImpact = CreateHint(string.Empty);
        private readonly StackPanel? _planButtons;
        private readonly Button? _addPlanButton;
        private readonly Button? _removePlanButton;
        private readonly TextBox? _plansBox;
        private readonly TextBox? _oneDragonBox;
        private readonly TextBox _scriptBox;
        private readonly TextBox? _scriptNameBox;

        private readonly TextBlock _scriptFieldsHeader;
        private readonly StackPanel _scriptFieldsPanel;
        private readonly StackPanel _scriptFieldsPager;
        private readonly Button _scriptPreviousButton;
        private readonly Button _scriptNextButton;
        private readonly TextBlock _scriptFieldPageText;
        private readonly TextBlock _accountFieldsHeader;
        private readonly StackPanel _accountFieldsPanel;
        private readonly StackPanel _accountFieldsPager;
        private readonly Button _accountPreviousButton;
        private readonly Button _accountNextButton;
        private readonly TextBlock _accountFieldPageText;
        private readonly TextBlock _planFieldsHeader;
        private readonly StackPanel _planFieldsPanel;
        private readonly StackPanel _planFieldsPager;
        private readonly Button _planPreviousButton;
        private readonly Button _planNextButton;
        private readonly TextBlock _planFieldPageText;

        private readonly List<MasFieldBinding> _scriptFieldBindings = new();
        private readonly List<MasFieldBinding> _accountFieldBindings = new();
        private readonly List<MasFieldBinding> _planFieldBindings = new();

        private readonly ObservableCollection<ComboBoxItem> _accountOptions = new();
        private readonly ObservableCollection<ComboBoxItem> _planAccountOptions = new();
        private readonly ObservableCollection<ComboBoxItem> _accountPlanOptions = new();
        private (ComboBox Picker, string Uid, bool FromPlan)? _pendingAccountSwitch;
        private bool _accountSwitchQueued;
        private bool _accountSwitchRunning;
        private bool _updatingAccountPicker;
        private bool _updatingAccountPlanPicker;
        private bool _updatingPlanAccountPicker;
        private bool _updatingPlanEditorPicker;
        private bool _updatingPlansJson;
        private bool _updatingScriptJson;
        private bool _plansJsonDirty;
        private bool _scriptJsonDirty;
        private bool _scriptFormEnabled = true;
        private bool _planFormEnabled = true;
        private int _scriptFieldCount;
        private int _planFieldCount;
        private string? _loadedPlanId;
        private int _scriptFieldPage;
        private int _accountFieldPage;
        private int _planFieldPage;

        internal TaskConfig Target { get; }
        internal MasComponents.Package Component { get; }
        internal MasProfile Profile { get; }
        internal string CurrentGroup { get; private set; } = string.Empty;

        internal bool IsDirty => !string.Equals(ContentFingerprint(Profile.ToJson()), _baselineFingerprint,
            StringComparison.Ordinal);

        internal bool HasPendingChanges()
        {
            if (IsDirty || _scriptJsonDirty || _plansJsonDirty) return true;
            if (_scriptFieldBindings.Any(binding => binding.HasPendingChanges())) return true;
            if (_accountFieldBindings.Any(binding => binding.HasPendingChanges())) return true;
            if (_planFieldBindings.Any(binding => binding.HasPendingChanges())) return true;
            var scriptName = _scriptNameBox?.Text ?? string.Empty;
            if (_scriptNameBox is not null &&
                !string.Equals(scriptName, Profile.ScriptName, StringComparison.Ordinal) &&
                !string.Equals(scriptName.Trim(), Profile.ScriptName, StringComparison.Ordinal))
                return true;
            var accountName = _nameBox.Text ?? string.Empty;
            if (!string.Equals(accountName, Profile.AccountName, StringComparison.Ordinal) &&
                !string.Equals(accountName.Trim(), Profile.AccountName, StringComparison.Ordinal))
                return true;
            if (Profile.HasAccountId)
            {
                var accountId = _idBox.Text ?? string.Empty;
                if (!string.Equals(accountId, Profile.AccountId, StringComparison.Ordinal) &&
                    !string.Equals(accountId.Trim(), Profile.AccountId, StringComparison.Ordinal))
                    return true;
            }
            if (Profile.UsesPassword &&
                !string.Equals(_passwordBox.Password ?? string.Empty, Profile.AccountPassword, StringComparison.Ordinal))
                return true;
            if (_enabledToggle.IsOn != Profile.AccountEnabled) return true;
            if (_oneDragonBox is not null)
            {
                var planText = _oneDragonBox.Text ?? string.Empty;
                if (!string.Equals(planText, Profile.BetterGiPlanText, StringComparison.Ordinal) &&
                    !string.Equals(planText.Trim(), Profile.BetterGiPlanText, StringComparison.Ordinal))
                    return true;
            }
            if (_accountPlanPicker is not null)
            {
                var key = (_accountPlanPicker.SelectedItem as ComboBoxItem)?.Tag as string ?? Profile.FixedPlanValue;
                if (!string.Equals(key, Profile.AccountPlanId, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        internal MasEditorSession(TasksPage owner, TaskConfig task, MasComponents.Package component,
            MasProfile profile, string storedProfileJson)
        {
            _owner = owner;
            Target = task;
            Component = component;
            Profile = profile;
            _pluginName = task.MasPlugin ?? string.Empty;
            _scriptPath = task.ScriptPath ?? string.Empty;
            _storedProfileJson = storedProfileJson;
            _baselineFingerprint = ContentFingerprint(profile.ToJson());

            _accountPicker = new ComboBox
            {
                Header = "选择账号",
                ItemsSource = _accountOptions,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            _addAccountButton = new Button { Content = "新增账号" };
            _removeAccountButton = new Button { Content = "删除当前账号" };
            _accountButtons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
            };
            _accountButtons.Children.Add(_addAccountButton);
            _accountButtons.Children.Add(_removeAccountButton);

            _nameBox = new TextBox { Header = "账号名称", Text = profile.AccountName };
            _idBox = new TextBox
            {
                Header = profile.FixedPlanValue == "Fixed" ? "账号 ID（加密保存）" : "游戏账号 / 手机号（加密保存）",
                Text = profile.AccountId,
            };
            _passwordBox = new PasswordBox
            {
                Header = "密码（加密保存）",
                Password = profile.AccountPassword,
            };
            _enabledToggle = new ToggleSwitch
            {
                Header = "启用账号",
                OnContent = "启用",
                OffContent = "停用",
                IsOn = profile.AccountEnabled,
            };
            _deviceBindingHint = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ThemeBrush("YomoriDangerSemanticBrush"),
            };
            _unbindDeviceButton = new Button { Content = "解除当前账号的设备绑定" };
            _deviceBindingPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
            _deviceBindingPanel.Children.Add(_deviceBindingHint);
            _deviceBindingPanel.Children.Add(_unbindDeviceButton);

            if (profile.UsesPlanMap)
            {
                _accountPlanPicker = new ComboBox
                {
                    Header = "当前账号使用的计划表",
                    ItemsSource = _accountPlanOptions,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                _planEditorPicker = new ComboBox
                {
                    Header = "选择要编辑的计划表",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                _planButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                _addPlanButton = new Button { Content = "新增计划表" };
                _removePlanButton = new Button { Content = "删除所选计划表" };
                _planButtons.Children.Add(_addPlanButton);
                _planButtons.Children.Add(_removePlanButton);
                _plansBox = new TextBox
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

            if (profile.SupportsBetterGiPlan)
            {
                _planAccountPicker = new ComboBox
                {
                    Header = "选择要编辑一条龙计划的账号",
                    ItemsSource = _planAccountOptions,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                _oneDragonBox = new TextBox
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

            _scriptBox = new TextBox
            {
                Header = "脚本配置（JSON）",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                MinHeight = 120,
                MaxHeight = 190,
                Text = profile.GetScriptJson(),
            };
            if (profile.Schema.HasScriptName)
            {
                _scriptNameBox = new TextBox
                {
                    Header = "脚本配置名称",
                    Text = profile.ScriptName,
                };
            }

            _scriptFieldsHeader = CreateFieldsHeader("运行设置");
            _scriptFieldsPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
            _scriptFieldsPager = CreateFieldPager(out _scriptPreviousButton, out _scriptNextButton,
                out _scriptFieldPageText);
            _accountFieldsHeader = CreateFieldsHeader("账号设置");
            _accountFieldsPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
            _accountFieldsPager = CreateFieldPager(out _accountPreviousButton, out _accountNextButton,
                out _accountFieldPageText);
            _planFieldsHeader = CreateFieldsHeader("计划内容");
            _planFieldsPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
            _planFieldsPager = CreateFieldPager(out _planPreviousButton, out _planNextButton,
                out _planFieldPageText);

            BuildGroups();
            RefreshAccountPicker(profile.SelectedAccountId);
            LoadScriptFields(resetPage: true);
            LoadCurrentAccount();
            if (_planEditorPicker is not null)
            {
                var initialPlan = profile.AccountPlanId;
                if (initialPlan == profile.FixedPlanValue || !profile.PlanIds.Contains(initialPlan))
                    initialPlan = profile.PlanIds.FirstOrDefault() ?? string.Empty;
                RefreshPlanEditorPicker(initialPlan);
                LoadPlanFields(resetPage: true);
            }
            WireEvents();
        }

        internal bool Matches(TaskConfig task) =>
            ReferenceEquals(Target, task) &&
            string.Equals(_pluginName, task.MasPlugin ?? string.Empty, StringComparison.Ordinal) &&
            string.Equals(_scriptPath, task.ScriptPath ?? string.Empty, StringComparison.Ordinal) &&
            string.Equals(_storedProfileJson, task.MasProfileJson ?? string.Empty, StringComparison.Ordinal);

        internal StackPanel PanelForGroup(string group) =>
            _groups.TryGetValue(NormalizeMasGroup(group), out var panel) ? panel : _groups[ScriptGroup];

        internal async Task<bool> ShowGroupAsync(string group)
        {
            group = NormalizeMasGroup(group);
            if (!ReferenceEquals(_owner._masDraft, this) || !_owner.IsSettingsTarget(Target)) return false;
            if (CurrentGroup.Length > 0 && !string.Equals(CurrentGroup, group, StringComparison.Ordinal))
            {
                if (!await TryCommitAllAsync("mas.profile.group-switch", "切换设置分组失败，请检查当前填写内容后重试。"))
                    return false;
                if (!ReferenceEquals(_owner._masDraft, this) || !_owner.IsSettingsTarget(Target)) return false;
            }
            if (CurrentGroup == AccountGroup && group == PlanGroup)
            {
                if (Profile.UsesPlanMap)
                {
                    RefreshPlanEditorPicker(Profile.AccountPlanId);
                    LoadPlanFields(resetPage: true);
                }
                else if (Profile.SupportsBetterGiPlan)
                {
                    RefreshPlanAccountPicker(Profile.SelectedAccountId);
                }
            }
            CurrentGroup = group;
            _owner.SetMasGroupContent(this, PanelForGroup(group));
            return true;
        }

        internal async Task<bool> PrepareForCommitAsync()
        {
            if (_scriptJsonDirty && HasPendingScriptFormChanges())
            {
                var choice = await AskConflictAsync("脚本配置");
                if (choice == MasConflictChoice.Cancel) return false;
                if (choice == MasConflictChoice.KeepForm)
                {
                    _scriptJsonDirty = false;
                    SyncScriptEditorFromProfile();
                    SetScriptFormEnabled(true);
                }
                else
                {
                    SyncScriptNameFromProfile();
                    LoadScriptFields(resetPage: false);
                }
            }
            if (_plansJsonDirty && _planFieldBindings.Any(binding => binding.HasPendingChanges()))
            {
                var choice = await AskConflictAsync("计划配置");
                if (choice == MasConflictChoice.Cancel) return false;
                if (choice == MasConflictChoice.KeepForm)
                {
                    _plansJsonDirty = false;
                    SyncPlansEditorFromProfile();
                    SetPlanFormEnabled(true);
                }
                else
                {
                    LoadPlanFields(resetPage: false);
                }
            }
            return true;
        }

        internal void CommitAll()
        {
            if (_plansJsonDirty) ApplyPlansEditor();
            else
            {
                FlushPlanFields();
                SyncPlansEditorFromProfile();
            }

            if (_scriptJsonDirty) ApplyScriptEditor();
            else
            {
                FlushScriptForm();
                SyncScriptEditorFromProfile();
            }

            FlushAccountForm();
            FlushScriptFields();
            FlushAccountFields();
            FlushPlanFields();
        }

        internal void ApplyScriptRoot()
        {
            Profile.SetScriptRootPath(
                MasProfile.ScriptValueFromScriptPath(Target.ScriptPath, Profile.Schema) ?? string.Empty);
        }

        internal void MarkSaved(string json)
        {
            _baselineFingerprint = ContentFingerprint(json);
            _storedProfileJson = Target.MasProfileJson ?? string.Empty;
            _scriptBox.IsReadOnly = false;
            if (_plansBox is not null) _plansBox.IsReadOnly = false;
            ClearError();
        }

        private static string ContentFingerprint(string json)
        {
            try
            {
                if (JsonNode.Parse(json) is JsonObject root)
                {
                    root.Remove("user");
                    return root.ToJsonString();
                }
            }
            catch (JsonException error)
            {
                FailureLog.Write("mas.profile.fingerprint", error, level: FailureLog.Level.Info);
            }
            return json;
        }

        internal void ShowError(string message)
        {
            foreach (var text in _saveStatusTexts)
            {
                text.Text = string.Empty;
                text.Visibility = Visibility.Collapsed;
            }
            foreach (var text in _errorTexts)
            {
                text.Text = message;
                text.Visibility = Visibility.Visible;
                if (text.IsLoaded) text.StartBringIntoView();
            }
        }

        internal void ClearError()
        {
            foreach (var text in _errorTexts)
            {
                text.Text = string.Empty;
                text.Visibility = Visibility.Collapsed;
            }
        }

        internal void SetSaveStatus(string message)
        {
            foreach (var text in _saveStatusTexts)
            {
                text.Text = message;
                text.Visibility = Visibility.Visible;
            }
        }

        private static TextBlock CreateFieldsHeader(string text) => new()
        {
            Text = text,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };

        private static TextBlock CreateHint(string text) => new()
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = ThemeBrush("YomoriTextSecondaryBrush"),
        };

        private static StackPanel CreateFieldPager(out Button previous, out Button next, out TextBlock status)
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

        private void BuildGroups()
        {
            var scriptPanel = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
            scriptPanel.Children.Add(CreateHint("这里的脚本设置由本任务内的账号共享。要更换托管程序，请打开「Yomori 管理」。"));
            if (_scriptNameBox is not null) scriptPanel.Children.Add(_scriptNameBox);
            scriptPanel.Children.Add(_scriptFieldsHeader);
            scriptPanel.Children.Add(_scriptFieldsPanel);
            scriptPanel.Children.Add(_scriptFieldsPager);
            scriptPanel.Children.Add(new Expander
            {
                Header = "高级 · 编辑脚本 JSON",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false,
                Content = _scriptBox,
            });
            scriptPanel.Children.Add(CreateHint(Profile.Schema.HasScriptRoot
                ? "保存时根据托管程序更新脚本路径。编辑 JSON 时，表单会暂时锁定。"
                : "编辑 JSON 时，表单会暂时锁定。校验失败时会保留原输入。"));
            AddFooter(scriptPanel, ScriptGroup);
            _groups[ScriptGroup] = scriptPanel;

            var accountPanel = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
            accountPanel.Children.Add(_accountPicker);
            accountPanel.Children.Add(_accountButtons);
            accountPanel.Children.Add(CreateHint("以下设置仅对选中的账号生效。切换账号前会先校验当前输入。"));
            accountPanel.Children.Add(_nameBox);
            if (Profile.HasAccountId) accountPanel.Children.Add(_idBox);
            if (Profile.UsesPassword) accountPanel.Children.Add(_passwordBox);
            accountPanel.Children.Add(_enabledToggle);
            accountPanel.Children.Add(_deviceBindingPanel);
            if (_accountPlanPicker is not null) accountPanel.Children.Add(_accountPlanPicker);
            if (Profile.UsesPlanMap || Profile.SupportsBetterGiPlan)
            {
                var editPlan = new HyperlinkButton
                {
                    Content = Profile.UsesPlanMap ? "管理共享计划表" : "编辑此账号的一条龙计划",
                    Padding = new Thickness(0, 4, 0, 4),
                };
                editPlan.Click += (_, _) => _owner.EnterSettingsGroup(PlanGroup);
                accountPanel.Children.Add(editPlan);
            }
            accountPanel.Children.Add(_accountFieldsHeader);
            accountPanel.Children.Add(_accountFieldsPanel);
            accountPanel.Children.Add(_accountFieldsPager);
            AddFooter(accountPanel, AccountGroup);
            _groups[AccountGroup] = accountPanel;

            var planPanel = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
            if (Profile.UsesPlanMap)
            {
                planPanel.Children.Add(_planEditorPicker);
                planPanel.Children.Add(_planImpact);
                planPanel.Children.Add(CreateHint("在这里切换计划不会改变账号绑定。要分配计划，请打开「账号」。"));
                if (_planButtons is not null) planPanel.Children.Add(_planButtons);
                planPanel.Children.Add(_planFieldsHeader);
                planPanel.Children.Add(_planFieldsPanel);
                planPanel.Children.Add(_planFieldsPager);
                if (_plansBox is not null)
                {
                    planPanel.Children.Add(new Expander
                    {
                        Header = "高级 · 编辑全部共享计划 JSON",
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        IsExpanded = false,
                        Content = _plansBox,
                    });
                    planPanel.Children.Add(CreateHint(
                        "编辑 JSON 时，计划表单会暂时锁定。删除共享计划前会列出受影响的账号。"));
                }
            }
            if (_oneDragonBox is not null)
            {
                if (_planAccountPicker is not null) planPanel.Children.Add(_planAccountPicker);
                planPanel.Children.Add(CreateHint("一条龙计划按账号独立保存。切换账号前会先校验当前输入。"));
                planPanel.Children.Add(_oneDragonBox);
            }
            if (!Profile.UsesPlanMap && !Profile.SupportsBetterGiPlan)
                planPanel.Children.Add(CreateHint("当前插件不声明可编辑的计划配置。"));
            AddFooter(planPanel, PlanGroup);
            _groups[PlanGroup] = planPanel;
        }

        private void AddFooter(StackPanel panel, string group)
        {
            var error = new TextBlock
            {
                Visibility = Visibility.Collapsed,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrush("YomoriDangerSemanticBrush"),
            };
            _errorTexts.Add(error);
            panel.Children.Add(error);

            var save = new Button { Content = "保存加密配置" };
            if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var style) && style is Style accent)
                save.Style = accent;
            AutomationProperties.SetName(save, "保存加密配置");
            save.Click += async (_, _) => { await _owner.SaveMasDraftFromEditorAsync(); };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(save);
            panel.Children.Add(row);

            var status = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ThemeBrush("YomoriSuccessBrush"),
                Visibility = Visibility.Collapsed,
            };
            _saveStatusTexts.Add(status);
            panel.Children.Add(status);
            panel.Children.Add(CreateHint(
                "账号、脚本与计划一起加密保存，仅当前 Windows 账户可读取。"));
        }

        private void WireEvents()
        {
            _scriptPreviousButton.Click += (_, _) => NavigateScriptFields(-1);
            _scriptNextButton.Click += (_, _) => NavigateScriptFields(1);
            _accountPreviousButton.Click += (_, _) => NavigateAccountFields(-1);
            _accountNextButton.Click += (_, _) => NavigateAccountFields(1);
            _planPreviousButton.Click += (_, _) => NavigatePlanFields(-1);
            _planNextButton.Click += (_, _) => NavigatePlanFields(1);
            _enabledToggle.Toggled += (_, _) => UpdateDeviceBindingState();
            _unbindDeviceButton.Click += OnUnbindDeviceClick;
            _accountPicker.SelectionChanged += OnAccountPickerSelectionChanged;
            _accountPicker.DropDownClosed += (_, _) => ScheduleAccountSwitch();
            _addAccountButton.Click += OnAddAccountClick;
            _removeAccountButton.Click += OnRemoveAccountClick;
            if (_accountPlanPicker is not null)
            {
                _accountPlanPicker.SelectionChanged += OnAccountPlanPickerSelectionChanged;
                _accountPlanPicker.DropDownClosed += (_, _) => ScheduleAccountSwitch();
            }
            if (_planAccountPicker is not null)
            {
                _planAccountPicker.SelectionChanged += OnPlanAccountPickerSelectionChanged;
                _planAccountPicker.DropDownClosed += (_, _) => ScheduleAccountSwitch();
            }
            if (_planEditorPicker is not null)
            {
                _planEditorPicker.SelectionChanged += OnPlanEditorPickerSelectionChanged;
                _planEditorPicker.DropDownClosed += (_, _) => ScheduleAccountSwitch();
            }
            if (_addPlanButton is not null) _addPlanButton.Click += OnAddPlanClick;
            if (_removePlanButton is not null) _removePlanButton.Click += OnRemovePlanClick;
            if (_plansBox is not null)
            {
                _plansBox.TextChanged += OnPlansBoxTextChanged;
                _plansBox.GotFocus += OnPlansBoxGotFocus;
                _plansBox.LostFocus += OnPlansBoxLostFocus;
            }
            _scriptBox.TextChanged += OnScriptBoxTextChanged;
            _scriptBox.GotFocus += OnScriptBoxGotFocus;
            _scriptBox.LostFocus += OnScriptBoxLostFocus;
        }

        private int FieldPageCount(int fieldCount) => (fieldCount + FieldPageSize - 1) / FieldPageSize;

        private int ClampFieldPage(int page, int fieldCount) =>
            fieldCount == 0 ? 0 : Math.Min(Math.Max(0, page), FieldPageCount(fieldCount) - 1);

        private void UpdateFieldPager(StackPanel pager, Button previous, Button next, TextBlock status,
            int fieldCount, int page, bool formEnabled = true)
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
            previous.IsEnabled = formEnabled && page > 0;
            next.IsEnabled = formEnabled && page + 1 < pageCount;
        }

        private string AccountLabel(string uid, int index)
        {
            var label = Profile.AccountDisplayName(uid).Trim();
            return label.Length == 0 ? $"账号 {index + 1}" : $"{index + 1}. {label}";
        }

        private void UpdateAccountButtons()
        {
            _accountPicker.Header = $"选择账号（{Profile.AccountCount} 个）";
            _addAccountButton.IsEnabled = Profile.AccountCount < MasProfile.MaxAccounts;
            _removeAccountButton.IsEnabled = Profile.AccountCount > 1;
        }

        private static void SyncPickerOptions(ComboBox picker, ObservableCollection<ComboBoxItem> items,
            IReadOnlyList<string> keys, Func<string, int, string> getLabel, string? selected)
        {
            // Keep native selection containers attached on a value-only refresh.
            for (var index = items.Count - 1; index >= 0; index--)
                if (items[index].Tag is string key && !keys.Contains(key, StringComparer.Ordinal))
                    items.RemoveAt(index);
            for (var index = 0; index < keys.Count; index++)
            {
                var key = keys[index];
                var item = items.FirstOrDefault(candidate => string.Equals(candidate.Tag as string, key, StringComparison.Ordinal));
                var label = getLabel(key, index);
                if (item is null)
                {
                    items.Insert(index, new ComboBoxItem { Content = label, Tag = key });
                    continue;
                }
                var current = items.IndexOf(item);
                if (current != index) items.Move(current, index);
                if (!string.Equals(item.Content as string, label, StringComparison.Ordinal))
                    item.Content = label;
            }
            var next = items.FirstOrDefault(item => string.Equals(item.Tag as string, selected, StringComparison.Ordinal))
                       ?? items.FirstOrDefault();
            if (!ReferenceEquals(picker.SelectedItem, next)) picker.SelectedItem = next;
        }

        private void RefreshAccountPicker(string? preferred = null)
        {
            _updatingAccountPicker = true;
            try
            {
                SyncPickerOptions(_accountPicker, _accountOptions, Profile.AccountIds, AccountLabel,
                    preferred ?? Profile.SelectedAccountId);
                UpdateAccountButtons();
            }
            finally
            {
                _updatingAccountPicker = false;
            }
        }

        private void RefreshAccountPlanPicker(string? preferred = null)
        {
            if (_accountPlanPicker is null) return;
            _updatingAccountPlanPicker = true;
            try
            {
                var keys = new[] { Profile.FixedPlanValue }
                    .Concat(Profile.PlanIds.Where(uid => !string.Equals(uid, Profile.FixedPlanValue, StringComparison.Ordinal)))
                    .ToArray();
                SyncPickerOptions(_accountPlanPicker, _accountPlanOptions, keys,
                    (uid, index) => index == 0
                        ? (Profile.FixedPlanValue == "Fixed" ? "固定配置" : "不使用计划表")
                        : Profile.PlanName(uid),
                    preferred ?? Profile.AccountPlanId);
            }
            finally
            {
                _updatingAccountPlanPicker = false;
            }
        }

        private void RefreshPlanAccountPicker(string? preferred = null)
        {
            if (_planAccountPicker is null) return;
            _updatingPlanAccountPicker = true;
            try
            {
                SyncPickerOptions(_planAccountPicker, _planAccountOptions, Profile.AccountIds, AccountLabel,
                    preferred ?? Profile.SelectedAccountId);
            }
            finally
            {
                _updatingPlanAccountPicker = false;
            }
        }

        private void RefreshPlanEditorPicker(string? preferred = null)
        {
            if (_planEditorPicker is null) return;
            _updatingPlanEditorPicker = true;
            try
            {
                var selected = preferred ?? _loadedPlanId ?? SelectedPlanId();
                var items = Profile.PlanIds
                    .Select(uid => new ComboBoxItem { Content = Profile.PlanName(uid), Tag = uid })
                    .ToList();
                _planEditorPicker.ItemsSource = items;
                _planEditorPicker.IsEnabled = items.Count > 0 && !_plansJsonDirty;
                _planEditorPicker.SelectedItem = items.FirstOrDefault(item =>
                    string.Equals(item.Tag as string, selected, StringComparison.Ordinal)) ?? items.FirstOrDefault();
            }
            finally
            {
                _updatingPlanEditorPicker = false;
            }
        }

        private void RestorePlanEditorSelection(string? uid)
        {
            if (_planEditorPicker is null) return;
            _updatingPlanEditorPicker = true;
            try
            {
                var items = _planEditorPicker.ItemsSource as IEnumerable<ComboBoxItem> ?? Enumerable.Empty<ComboBoxItem>();
                _planEditorPicker.SelectedItem = items.FirstOrDefault(item =>
                    string.Equals(item.Tag as string, uid, StringComparison.Ordinal));
            }
            finally
            {
                _updatingPlanEditorPicker = false;
            }
        }

        private string PreferredPlanEditorSelection()
        {
            var selected = SelectedPlanId();
            if (selected is not null) return selected;
            var assigned = Profile.AccountPlanId;
            if (assigned != Profile.FixedPlanValue && Profile.PlanIds.Contains(assigned)) return assigned;
            return Profile.PlanIds.FirstOrDefault() ?? string.Empty;
        }

        private void UpdateDeviceBindingState()
        {
            var fields = MasAccountDeviceBindings(Profile.User);
            if (fields.Length == 0)
            {
                _deviceBindingPanel.Visibility = Visibility.Collapsed;
                _deviceBindingHint.Text = string.Empty;
                return;
            }
            _deviceBindingPanel.Visibility = Visibility.Visible;
            var fieldList = string.Join("、", fields);
            _deviceBindingHint.Text = _enabledToggle.IsOn
                ? $"当前宿主不支持由 MAS 接管游戏与模拟器设备；当前账号仍保存了绑定字段：{fieldList}（位于 game 或 Game 组）。请解除绑定或停用账号后再保存。"
                : $"当前账号已停用，保存或加入队列时不会因这些 game/device 绑定字段（{fieldList}）被拦截；如要启用该账号，请先解除绑定。";
        }

        private void LoadCurrentAccount()
        {
            _nameBox.Text = Profile.AccountName;
            _idBox.Text = Profile.AccountId;
            _passwordBox.Password = Profile.AccountPassword;
            _enabledToggle.IsOn = Profile.AccountEnabled;
            UpdateDeviceBindingState();
            if (_oneDragonBox is not null) _oneDragonBox.Text = Profile.BetterGiPlanText;
            RefreshAccountPlanPicker(Profile.AccountPlanId);
            RefreshPlanAccountPicker(Profile.SelectedAccountId);
            LoadAccountFields(resetPage: true);
        }

        private void LoadScriptFields(bool resetPage = false)
        {
            var fields = Profile.AvailableScriptFields;
            if (resetPage) _scriptFieldPage = 0;
            _scriptFieldPage = ClampFieldPage(_scriptFieldPage, fields.Count);
            _scriptFieldBindings.Clear();
            _scriptFieldsPanel.Children.Clear();
            if (fields.Count > 0)
            {
                var pageFields = fields.Skip(_scriptFieldPage * FieldPageSize).Take(FieldPageSize);
                var groupOrdinals = MasEditorLocalization.BuildGenericGroupOrdinals(fields, Component.Module);
                AddMasFieldControls(_scriptFieldsPanel, _scriptFieldBindings, pageFields,
                    field => Profile.GetConfigValue(field.Section, field.Group, field.Field),
                    (field, value) => Profile.SetConfigValue(field.Section, field.Group, field.Field, value),
                    Component.Module, groupOrdinals);
            }
            var visible = fields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _scriptFieldsHeader.Visibility = _scriptFieldsPanel.Visibility = visible;
            _scriptFieldCount = fields.Count;
            UpdateFieldPager(_scriptFieldsPager, _scriptPreviousButton, _scriptNextButton, _scriptFieldPageText,
                fields.Count, _scriptFieldPage, _scriptFormEnabled);
            if (_scriptJsonDirty) SetScriptFormEnabled(false);
        }

        private void LoadAccountFields(bool resetPage = false)
        {
            var fields = Profile.AvailableAccountFields;
            if (resetPage) _accountFieldPage = 0;
            _accountFieldPage = ClampFieldPage(_accountFieldPage, fields.Count);
            _accountFieldBindings.Clear();
            _accountFieldsPanel.Children.Clear();
            if (fields.Count > 0)
            {
                var pageFields = fields.Skip(_accountFieldPage * FieldPageSize).Take(FieldPageSize);
                var groupOrdinals = MasEditorLocalization.BuildGenericGroupOrdinals(fields, Component.Module);
                AddMasFieldControls(_accountFieldsPanel, _accountFieldBindings, pageFields,
                    field => Profile.GetConfigValue(field.Section, field.Group, field.Field),
                    (field, value) => Profile.SetConfigValue(field.Section, field.Group, field.Field, value),
                    Component.Module, groupOrdinals);
            }
            var visible = fields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _accountFieldsHeader.Visibility = _accountFieldsPanel.Visibility = visible;
            UpdateFieldPager(_accountFieldsPager, _accountPreviousButton, _accountNextButton, _accountFieldPageText,
                fields.Count, _accountFieldPage);
        }

        private string? SelectedPlanId()
        {
            var key = (_planEditorPicker?.SelectedItem as ComboBoxItem)?.Tag as string;
            return key is not null && Profile.PlanIds.Contains(key) ? key : null;
        }

        private void LoadPlanFields(bool resetPage = false)
        {
            _loadedPlanId = SelectedPlanId();
            if (_loadedPlanId is { } planId)
            {
                var accounts = MasAccountsUsingPlan(Profile, planId);
                _planImpact.Text = accounts.Count == 0 ? "当前没有账号使用这张计划表。"
                    : $"更改将影响 {accounts.Count} 个账号，包括{string.Join("、", accounts.Take(3))}{(accounts.Count > 3 ? "等" : "")}。";
            }
            else _planImpact.Text = "尚无共享计划表，可先新增一张。";
            IReadOnlyList<MasConfigField> fields = _loadedPlanId is null
                ? Array.Empty<MasConfigField>()
                : Profile.AvailablePlanFields(_loadedPlanId);
            if (resetPage) _planFieldPage = 0;
            _planFieldPage = ClampFieldPage(_planFieldPage, fields.Count);
            _planFieldBindings.Clear();
            _planFieldsPanel.Children.Clear();
            if (_loadedPlanId is { } planUid && fields.Count > 0)
            {
                var pageFields = fields.Skip(_planFieldPage * FieldPageSize).Take(FieldPageSize);
                var groupOrdinals = MasEditorLocalization.BuildGenericGroupOrdinals(fields, Component.Module);
                AddMasFieldControls(_planFieldsPanel, _planFieldBindings, pageFields,
                    field => Profile.GetPlanConfigValue(planUid, field.Group, field.Field),
                    (field, value) => Profile.SetPlanConfigValue(planUid, field.Group, field.Field, value),
                    Component.Module, groupOrdinals);
            }
            var visible = _loadedPlanId is not null && fields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _planFieldsHeader.Visibility = _planFieldsPanel.Visibility = visible;
            _planFieldCount = fields.Count;
            UpdateFieldPager(_planFieldsPager, _planPreviousButton, _planNextButton, _planFieldPageText,
                fields.Count, _planFieldPage, _planFormEnabled);
            if (_plansJsonDirty) SetPlanFormEnabled(false);
        }

        private void SetScriptFormEnabled(bool enabled)
        {
            _scriptFormEnabled = enabled;
            SetPanelControlsEnabled(_scriptFieldsPanel, enabled);
            if (_scriptNameBox is not null) _scriptNameBox.IsEnabled = enabled;
            UpdateFieldPager(_scriptFieldsPager, _scriptPreviousButton, _scriptNextButton, _scriptFieldPageText,
                _scriptFieldCount, _scriptFieldPage, enabled);
        }

        private void SetPlanFormEnabled(bool enabled)
        {
            _planFormEnabled = enabled;
            SetPanelControlsEnabled(_planFieldsPanel, enabled);
            if (_planEditorPicker is not null) _planEditorPicker.IsEnabled = enabled && Profile.PlanIds.Count > 0;
            UpdateFieldPager(_planFieldsPager, _planPreviousButton, _planNextButton, _planFieldPageText,
                _planFieldCount, _planFieldPage, enabled);
        }

        private static void SetPanelControlsEnabled(Panel panel, bool enabled)
        {
            foreach (var child in panel.Children)
            {
                if (child is Control control) control.IsEnabled = enabled;
                else if (child is Panel nested) SetPanelControlsEnabled(nested, enabled);
            }
        }

        private void FlushScriptForm()
        {
            if (_scriptNameBox is not null)
            {
                var raw = _scriptNameBox.Text ?? string.Empty;
                if (!string.Equals(raw, Profile.ScriptName, StringComparison.Ordinal) &&
                    !string.Equals(raw.Trim(), Profile.ScriptName, StringComparison.Ordinal))
                    Profile.ScriptName = raw.Trim();
            }
            FlushScriptFields();
        }

        private bool HasPendingScriptFormChanges()
        {
            if (_scriptNameBox is not null)
            {
                var raw = _scriptNameBox.Text ?? string.Empty;
                if (!string.Equals(raw, Profile.ScriptName, StringComparison.Ordinal) &&
                    !string.Equals(raw.Trim(), Profile.ScriptName, StringComparison.Ordinal))
                    return true;
            }
            return _scriptFieldBindings.Any(binding => binding.HasPendingChanges());
        }

        private void SyncScriptNameFromProfile()
        {
            if (_scriptNameBox is not null) _scriptNameBox.Text = Profile.ScriptName;
        }

        private void FlushScriptFields()
        {
            foreach (var binding in _scriptFieldBindings) binding.Save();
        }

        private void FlushAccountFields()
        {
            foreach (var binding in _accountFieldBindings) binding.Save();
        }

        private void FlushPlanFields()
        {
            foreach (var binding in _planFieldBindings) binding.Save();
        }

        private void SyncPlansEditorFromProfile()
        {
            if (_plansBox is null || _plansJsonDirty || _updatingPlansJson) return;
            var text = Profile.GetPlansJson();
            if (string.Equals(_plansBox.Text, text, StringComparison.Ordinal)) return;
            _updatingPlansJson = true;
            try
            {
                _plansBox.Text = text;
            }
            finally
            {
                _updatingPlansJson = false;
            }
        }

        private void ApplyPlansEditor()
        {
            if (_plansBox is null || !_plansJsonDirty) return;
            var preferred = _loadedPlanId ?? SelectedPlanId() ?? string.Empty;
            var plansText = _plansBox.Text ?? string.Empty;
            try
            {
                if (JsonNode.Parse(plansText) is JsonObject candidate)
                {
                    var remaining = candidate.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
                    var affectedPlans = new List<string>();
                    foreach (var planUid in Profile.PlanIds.Where(uid => !remaining.Contains(uid)))
                    {
                        var accounts = MasAccountsUsingPlan(Profile, planUid);
                        if (accounts.Count == 0) continue;
                        affectedPlans.Add($"「{Profile.PlanName(planUid)}」（{string.Join("、", accounts)}）");
                    }
                    if (affectedPlans.Count > 0)
                    {
                        throw new InvalidDataException(
                            "计划 JSON 移除了仍被账号使用的共享计划表：" + string.Join("；", affectedPlans) +
                            "。请先调整这些账号的计划绑定，或使用「删除所选计划表」确认受影响账号后再删除。");
                    }
                }
            }
            catch (JsonException error)
            {
                FailureLog.Write("mas.profile.plans-usage", error, level: FailureLog.Level.Info);
            }
            Profile.SetPlansJson(plansText);
            _plansJsonDirty = false;
            SetPlanFormEnabled(true);
            RefreshAccountPlanPicker(Profile.AccountPlanId);
            var next = preferred.Length > 0 && Profile.PlanIds.Contains(preferred)
                ? preferred
                : Profile.AccountPlanId;
            if (next == Profile.FixedPlanValue || !Profile.PlanIds.Contains(next))
                next = Profile.PlanIds.FirstOrDefault() ?? string.Empty;
            RefreshPlanEditorPicker(next);
            SyncPlansEditorFromProfile();
            LoadPlanFields(resetPage: true);
        }

        private void SyncScriptEditorFromProfile()
        {
            if (_scriptJsonDirty || _updatingScriptJson) return;
            var text = Profile.GetScriptJson();
            if (string.Equals(_scriptBox.Text, text, StringComparison.Ordinal)) return;
            _updatingScriptJson = true;
            try
            {
                _scriptBox.Text = text;
            }
            finally
            {
                _updatingScriptJson = false;
            }
        }

        private void ApplyScriptEditor()
        {
            if (!_scriptJsonDirty) return;
            Profile.SetScriptJson(_scriptBox.Text ?? string.Empty);
            _scriptJsonDirty = false;
            SetScriptFormEnabled(true);
            SyncScriptNameFromProfile();
            LoadScriptFields();
            SyncScriptEditorFromProfile();
        }

        private void FlushAccountForm()
        {
            var rawName = _nameBox.Text ?? string.Empty;
            if (!string.Equals(rawName, Profile.AccountName, StringComparison.Ordinal))
                Profile.AccountName = rawName.Trim();
            if (Profile.HasAccountId)
            {
                var rawId = _idBox.Text ?? string.Empty;
                if (!string.Equals(rawId, Profile.AccountId, StringComparison.Ordinal))
                    Profile.AccountId = rawId.Trim();
            }
            if (Profile.UsesPassword)
            {
                var passwordValue = _passwordBox.Password ?? string.Empty;
                if (!string.Equals(passwordValue, Profile.AccountPassword, StringComparison.Ordinal))
                    Profile.AccountPassword = passwordValue;
            }
            if (_enabledToggle.IsOn != Profile.AccountEnabled)
                Profile.AccountEnabled = _enabledToggle.IsOn;
            if (_oneDragonBox is not null)
            {
                var text = _oneDragonBox.Text ?? string.Empty;
                if (!string.Equals(text, Profile.BetterGiPlanText, StringComparison.Ordinal))
                    Profile.BetterGiPlanText = text;
            }
            if (_accountPlanPicker is not null)
            {
                var key = (_accountPlanPicker.SelectedItem as ComboBoxItem)?.Tag as string ?? Profile.FixedPlanValue;
                if (key != Profile.FixedPlanValue && !Profile.PlanIds.Contains(key))
                    throw new InvalidDataException("所选计划表不在计划配置中，请重新选择或新增计划表。");
                if (!string.Equals(key, Profile.AccountPlanId, StringComparison.Ordinal))
                    Profile.AccountPlanId = key;
            }
        }

        private void NavigateScriptFields(int delta)
        {
            if (_scriptFieldPage + delta < 0) return;
            var previous = _scriptFieldPage;
            try
            {
                if (_scriptJsonDirty)
                {
                    ApplyScriptEditor();
                    ClearError();
                    return;
                }
                FlushScriptFields();
                _scriptFieldPage += delta;
                LoadScriptFields();
                SyncScriptEditorFromProfile();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                _scriptFieldPage = previous;
                FailureLog.Write("mas.profile.script-page", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                _scriptFieldPage = previous;
                FailureLog.Write("mas.profile.script-page", error);
                ShowError("切换脚本字段页失败，请检查当前填写内容后重试。");
            }
        }

        private void NavigateAccountFields(int delta)
        {
            if (_accountFieldPage + delta < 0) return;
            var previous = _accountFieldPage;
            try
            {
                FlushAccountFields();
                _accountFieldPage += delta;
                LoadAccountFields();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                _accountFieldPage = previous;
                FailureLog.Write("mas.profile.account-page", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                _accountFieldPage = previous;
                FailureLog.Write("mas.profile.account-page", error);
                ShowError("切换账号字段页失败，请检查当前填写内容后重试。");
            }
        }

        private void NavigatePlanFields(int delta)
        {
            if (_planFieldPage + delta < 0) return;
            var previous = _planFieldPage;
            try
            {
                if (_plansJsonDirty)
                {
                    ApplyPlansEditor();
                    ClearError();
                    return;
                }
                FlushPlanFields();
                SyncPlansEditorFromProfile();
                _planFieldPage += delta;
                LoadPlanFields();
                ClearError();
            }
            catch (InvalidDataException error)
            {
                _planFieldPage = previous;
                FailureLog.Write("mas.profile.plan-page", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                _planFieldPage = previous;
                FailureLog.Write("mas.profile.plan-page", error);
                ShowError("切换计划字段页失败，请检查当前填写内容后重试。");
            }
        }

        private async Task<bool> TryCommitAllAsync(string logScope, string genericError)
        {
            if (!ReferenceEquals(_owner._masDraft, this) || !_owner._isPageLoaded ||
                !_owner.IsSettingsTarget(Target) || !Matches(Target))
            {
                ShowError("当前任务、通道或页面状态已变化，不能继续修改此草稿。");
                return false;
            }
            if (!await PrepareForCommitAsync()) return false;
            if (!ReferenceEquals(_owner._masDraft, this) || !_owner._isPageLoaded ||
                !_owner.IsSettingsTarget(Target) || !Matches(Target))
            {
                ShowError("当前任务、通道或页面状态已变化，不能继续修改此草稿。");
                return false;
            }
            try
            {
                CommitAll();
                ClearError();
                return true;
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write(logScope, error, level: FailureLog.Level.Info);
                ShowError(error.Message);
                return false;
            }
            catch (Exception error)
            {
                FailureLog.Write(logScope, error);
                ShowError(genericError);
                return false;
            }
        }

        private void OnPlanAccountPickerSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_updatingPlanAccountPicker && _planAccountPicker is { } picker)
                RequestAccountSwitch(picker, fromPlan: true);
        }

        private bool IsCurrentAccountEditor(ComboBox picker) =>
            picker.IsLoaded && ReferenceEquals(_owner._masDraft, this) && _owner._isPageLoaded &&
            _owner.IsSettingsTarget(Target) && Matches(Target);

        private bool IsAccountSwitchPopupOpen() =>
            _accountPicker.IsDropDownOpen || _planAccountPicker?.IsDropDownOpen == true ||
            _accountPlanPicker?.IsDropDownOpen == true || _planEditorPicker?.IsDropDownOpen == true;

        private void RequestAccountSwitch(ComboBox picker, bool fromPlan)
        {
            if ((picker.SelectedItem as ComboBoxItem)?.Tag is not string uid ||
                string.IsNullOrEmpty(uid) || !IsCurrentAccountEditor(picker))
                return;
            if (!_accountSwitchRunning && _pendingAccountSwitch is null &&
                string.Equals(uid, Profile.SelectedAccountId, StringComparison.Ordinal))
                return;
            _pendingAccountSwitch = (picker, uid, fromPlan);
            ScheduleAccountSwitch();
        }

        private void ScheduleAccountSwitch()
        {
            if (_accountSwitchQueued || _accountSwitchRunning || _pendingAccountSwitch is not { } request)
                return;
            if (!IsCurrentAccountEditor(request.Picker))
            {
                _pendingAccountSwitch = null;
                return;
            }
            if (IsAccountSwitchPopupOpen()) return;

            // XAML can still be committing selection/focus inside SelectionChanged/DropDownClosed.
            _accountSwitchQueued = true;
            if (request.Picker.DispatcherQueue?.TryEnqueue(ApplyPendingAccountSwitch) == true) return;
            _accountSwitchQueued = false;
            _pendingAccountSwitch = null;
            FailureLog.Write("mas.profile.account-switch.enqueue", level: FailureLog.Level.Warning);
        }

        private void RestoreAccountSwitchSelection()
        {
            RefreshAccountPicker(Profile.SelectedAccountId);
            RefreshPlanAccountPicker(Profile.SelectedAccountId);
        }

        private async void ApplyPendingAccountSwitch()
        {
            _accountSwitchQueued = false;
            if (_pendingAccountSwitch is not { } request) return;
            if (!IsCurrentAccountEditor(request.Picker))
            {
                _pendingAccountSwitch = null;
                return;
            }
            if (IsAccountSwitchPopupOpen()) return;

            _pendingAccountSwitch = null;
            _accountSwitchRunning = true;
            var previous = Profile.SelectedAccountId;
            var logScope = request.FromPlan ? "mas.profile.plan-account-select" : "mas.profile.account-select";
            var genericError = request.FromPlan
                ? "切换一条龙计划所属账号失败，请检查当前填写内容后重试。"
                : "切换账号失败，请检查当前填写内容后重试。";
            var start = Stopwatch.GetTimestamp();
            var changed = false;
            try
            {
                if (string.Equals(request.Uid, previous, StringComparison.Ordinal))
                {
                    RestoreAccountSwitchSelection();
                    return;
                }

                var committed = await TryCommitAllAsync(logScope, genericError);
                if (!IsCurrentAccountEditor(request.Picker) || _pendingAccountSwitch is not null ||
                    !string.Equals(Profile.SelectedAccountId, previous, StringComparison.Ordinal))
                    return;
                if (IsAccountSwitchPopupOpen())
                {
                    _pendingAccountSwitch = request;
                    return;
                }
                if (!committed)
                {
                    RestoreAccountSwitchSelection();
                    return;
                }

                if (!Profile.SelectAccount(request.Uid))
                {
                    FailureLog.Write("mas.profile.account-switch.missing", level: FailureLog.Level.Warning);
                    RestoreAccountSwitchSelection();
                    ShowError("所选账号不存在，请刷新后重试。");
                    return;
                }

                changed = true;
                RefreshAccountPicker(request.Uid);
                LoadCurrentAccount();
                ClearError();
            }
            catch (Exception error)
            {
                FailureLog.Write(changed ? "mas.profile.account-switch.load" : "mas.profile.account-switch.prepare",
                    code: error.HResult, elapsedMs: (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                if (IsCurrentAccountEditor(request.Picker) && !IsAccountSwitchPopupOpen())
                    TryRestoreAccountSwitch(previous, changed, genericError);
            }
            finally
            {
                _accountSwitchRunning = false;
                ScheduleAccountSwitch();
            }
        }

        private void TryRestoreAccountSwitch(string previous, bool changed, string errorMessage)
        {
            try
            {
                if (changed && Profile.SelectAccount(previous)) LoadCurrentAccount();
                RestoreAccountSwitchSelection();
                ShowError(errorMessage);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.account-switch.restore", code: error.HResult);
            }
        }

        private async Task<MasConflictChoice> AskConflictAsync(string section)
        {
            var dialog = new ContentDialog
            {
                Title = $"{section}同时有表单和 JSON 修改",
                Content = "两侧的未应用修改无法自动合并。请选择保留表单或保留 JSON；另一侧未应用的修改会被覆盖。选择「继续编辑」可先取消。",
                PrimaryButtonText = "保留表单",
                SecondaryButtonText = "保留 JSON",
                CloseButtonText = "继续编辑",
                DefaultButton = ContentDialogButton.Close,
            };
            var result = await DialogHelper.ShowAsync(dialog);
            if (!ReferenceEquals(_owner._masDraft, this) || !_owner._isPageLoaded ||
                !_owner.IsSettingsTarget(Target) || !Matches(Target))
                return MasConflictChoice.Cancel;
            return result switch
            {
                ContentDialogResult.Primary => MasConflictChoice.KeepForm,
                ContentDialogResult.Secondary => MasConflictChoice.KeepJson,
                _ => MasConflictChoice.Cancel,
            };
        }

        private async void OnUnbindDeviceClick(object sender, RoutedEventArgs e)
        {
            if (!await TryCommitAllAsync("mas.profile.device-binding-remove",
                    "解除设备绑定失败，请检查当前填写内容后重试。")) return;
            try
            {
                if (MasRemoveAccountDeviceBindings(Profile.User)) LoadCurrentAccount();
                else UpdateDeviceBindingState();
                ClearError();
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.device-binding-remove", error);
                ShowError("解除设备绑定失败，请检查当前填写内容后重试。");
            }
        }

        private void OnAccountPickerSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_updatingAccountPicker)
                RequestAccountSwitch(_accountPicker, fromPlan: false);
        }

        private async void OnAddAccountClick(object sender, RoutedEventArgs e)
        {
            if (!await TryCommitAllAsync("mas.profile.account-add", "新增账号失败，请检查当前填写内容后重试。"))
                return;
            if (!ReferenceEquals(_owner._masDraft, this)) return;
            try
            {
                var uid = Profile.AddAccount();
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
        }

        private async void OnRemoveAccountClick(object sender, RoutedEventArgs e)
        {
            if (Profile.AccountCount <= 1)
            {
                ShowError("至少保留一个账号。");
                return;
            }
            if (!await TryCommitAllAsync("mas.profile.account-remove", "删除账号失败，请检查当前填写内容后重试。"))
                return;
            if (!ReferenceEquals(_owner._masDraft, this)) return;
            try
            {
                if (!Profile.RemoveAccount(Profile.SelectedAccountId))
                    throw new InvalidDataException("当前账号不存在，无法删除。");
                RefreshAccountPicker(Profile.SelectedAccountId);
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
        }

        private async void OnAccountPlanPickerSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingAccountPlanPicker) return;
            var key = (_accountPlanPicker?.SelectedItem as ComboBoxItem)?.Tag as string;
            if (key is null || string.Equals(key, Profile.AccountPlanId, StringComparison.Ordinal)) return;
            var previous = Profile.AccountPlanId;
            if (!await TryCommitAllAsync("mas.profile.account-plan", "设置账号计划失败，请检查当前填写内容后重试。"))
            {
                RefreshAccountPlanPicker(previous);
                return;
            }
            if (!ReferenceEquals(_owner._masDraft, this)) return;
            RefreshAccountPlanPicker(key);
            ClearError();
        }

        private async void OnPlanEditorPickerSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingPlanEditorPicker) return;
            var requested = (_planEditorPicker?.SelectedItem as ComboBoxItem)?.Tag as string;
            if (string.IsNullOrEmpty(requested) || string.Equals(requested, _loadedPlanId, StringComparison.Ordinal))
                return;
            var previous = _loadedPlanId;
            if (!await TryCommitAllAsync("mas.profile.plan-select", "切换计划表失败，请检查当前填写内容后重试。"))
            {
                RestorePlanEditorSelection(previous);
                return;
            }
            if (!ReferenceEquals(_owner._masDraft, this)) return;
            if (!Profile.PlanIds.Contains(requested))
            {
                RefreshPlanEditorPicker(PreferredPlanEditorSelection());
                LoadPlanFields(resetPage: true);
                ClearError();
                return;
            }
            RestorePlanEditorSelection(requested);
            _loadedPlanId = requested;
            LoadPlanFields(resetPage: true);
            ClearError();
        }

        private async void OnAddPlanClick(object sender, RoutedEventArgs e)
        {
            if (!await TryCommitAllAsync("mas.profile.plan-add", "新增计划表失败，请检查当前填写内容后重试。"))
                return;
            if (!ReferenceEquals(_owner._masDraft, this)) return;
            try
            {
                var uid = Profile.AddPlan();
                SyncPlansEditorFromProfile();
                RefreshAccountPlanPicker(Profile.AccountPlanId);
                RefreshPlanEditorPicker(uid);
                LoadPlanFields(resetPage: true);
                ClearError();
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.profile.plan-add", error, level: FailureLog.Level.Info);
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.plan-add", error);
                ShowError("新增计划表失败，请检查当前填写内容后重试。");
            }
        }

        private async void OnRemovePlanClick(object sender, RoutedEventArgs e)
        {
            if (!await TryCommitAllAsync("mas.profile.plan-remove", "删除计划表失败，请检查当前填写内容后重试。"))
                return;
            if (!ReferenceEquals(_owner._masDraft, this)) return;
            var selected = _loadedPlanId ?? SelectedPlanId();
            if (selected is null || !Profile.PlanIds.Contains(selected))
            {
                ShowError("请先选择要删除的计划表。");
                return;
            }
            var affected = MasAccountsUsingPlan(Profile, selected);
            var planName = Profile.PlanName(selected).Trim();
            var message = affected.Count == 0
                ? $"将删除共享计划表「{planName}」。没有账号正在使用它，其他计划与账号不受影响。"
                : $"将删除共享计划表「{planName}」。以下 {affected.Count} 个账号正在使用它，删除后这些账号将改用固定配置（{Profile.FixedPlanValue}）：\n" +
                  string.Join("\n", affected.Select(account => "· " + account));
            var dialog = new ContentDialog
            {
                Title = "删除共享计划表",
                Content = message,
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            var result = await DialogHelper.ShowAsync(dialog);
            if (!ReferenceEquals(_owner._masDraft, this) || !_owner.IsSettingsTarget(Target)) return;
            if (result != ContentDialogResult.Primary) return;
            if (!Profile.RemovePlan(selected))
            {
                ShowError("所选计划表不存在，请先应用当前 JSON 中的计划表。");
                return;
            }
            SyncPlansEditorFromProfile();
            RefreshAccountPlanPicker(Profile.AccountPlanId);
            RefreshPlanEditorPicker(PreferredPlanEditorSelection());
            LoadPlanFields(resetPage: true);
            ClearError();
        }

        private void OnPlansBoxTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_updatingPlansJson) return;
            if (!_plansJsonDirty)
            {
                _plansJsonDirty = true;
                SetPlanFormEnabled(false);
            }
            ClearError();
        }

        private void OnPlansBoxGotFocus(object sender, RoutedEventArgs e)
        {
            if (_plansJsonDirty) return;
            try
            {
                FlushPlanFields();
                SyncPlansEditorFromProfile();
                if (_plansBox is not null) _plansBox.IsReadOnly = false;
                ClearError();
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.profile.plans-focus", error, level: FailureLog.Level.Info);
                if (_plansBox is not null) _plansBox.IsReadOnly = true;
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.plans-focus", error);
                if (_plansBox is not null) _plansBox.IsReadOnly = true;
                ShowError("切换计划 JSON 编辑失败，请检查当前填写内容后重试。");
            }
        }

        private void OnPlansBoxLostFocus(object sender, RoutedEventArgs e)
        {
            if (!_plansJsonDirty) return;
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
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.plans-input", error);
                ShowError("计划 JSON 应用失败，请检查填写内容后重试。");
            }
        }

        private void OnScriptBoxTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_updatingScriptJson) return;
            if (!_scriptJsonDirty)
            {
                _scriptJsonDirty = true;
                SetScriptFormEnabled(false);
            }
            ClearError();
        }

        private void OnScriptBoxGotFocus(object sender, RoutedEventArgs e)
        {
            if (_scriptJsonDirty) return;
            try
            {
                FlushScriptForm();
                SyncScriptEditorFromProfile();
                _scriptBox.IsReadOnly = false;
                ClearError();
            }
            catch (InvalidDataException error)
            {
                FailureLog.Write("mas.profile.script-focus", error, level: FailureLog.Level.Info);
                _scriptBox.IsReadOnly = true;
                ShowError(error.Message);
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.script-focus", error);
                _scriptBox.IsReadOnly = true;
                ShowError("切换脚本 JSON 编辑失败，请检查当前填写内容后重试。");
            }
        }

        private void OnScriptBoxLostFocus(object sender, RoutedEventArgs e)
        {
            if (!_scriptJsonDirty) return;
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
            catch (Exception error)
            {
                FailureLog.Write("mas.profile.script-input", error);
                ShowError("脚本 JSON 应用失败，请检查填写内容后重试。");
            }
        }
    }
}
