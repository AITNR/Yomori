using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class TasksPage
{
    private void RefreshMasSummary(TaskConfig? task)
    {
        if (MasSection is null) return;
        if (task is null || task.MasPlugin is null || !task.IsScriptTask)
        {
            MasSection.Visibility = Visibility.Collapsed;
            return;
        }

        MasSection.Visibility = Visibility.Visible;
        var component = MasComponents.Find(task.MasPlugin) ?? MasComponents.FindTarget(task.MasPlugin);
        MasPluginTitle.Text = component is null
            ? $"MAS 任务 · {task.MasPlugin}"
            : $"{component.DisplayName} · {component.ScriptType} · 受信清单版本 {component.Version}";
        var lines = new List<string>();
        if (component is null)
            lines.Add("当前 Yomori 构建未内置该插件的受信清单，无法安装执行；目录浏览或导入不等同于兼容。");
        else if (!component.Ready)
            lines.Add("尚未安装本版组件，请先在 MAS 插件中心安装。");
        else if (!component.SupportsExecution || !component.SupportsMode("AutoProxy"))
            lines.Add("该插件未声明本地用户独立执行会话，或其运行权限无法由普通账户 Worker 满足，当前仅可安装。");
        if (ScriptRunsOnRemoteHost(task))
            lines.Add(MasRemoteTransport.Enabled
                ? "已显式开启跨电脑 MAS 执行；主控端与目标代理都需设置 YOMORI_ENABLE_REMOTE_MAS=1，且目标代理需为支持该能力的版本。"
                : "跨电脑 MAS 执行默认关闭；需在主控端与目标代理显式设置 YOMORI_ENABLE_REMOTE_MAS=1 并重启后才可使用。");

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
        MasProfileHint.Text = "账号与计划字段按插件声明编辑；全部账号、ID、密码与计划正文整体经当前 Windows 账户的 DPAPI 加密保存在任务配置中，不写入日志。";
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
        var component = MasComponents.FindTarget(task.MasPlugin!) ?? MasComponents.Find(task.MasPlugin!);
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

        var updatingAccountPicker = false;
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
        void RefreshPlanPickerAfterPlanEdit()
        {
            var selected = (planPicker?.SelectedItem as ComboBoxItem)?.Tag as string;
            var preferred = !string.IsNullOrEmpty(selected) &&
                            (selected == profile.FixedPlanValue || profile.PlanIds.Contains(selected))
                ? selected
                : profile.AccountPlanId;
            RefreshPlanPicker(preferred);
        }
        void LoadCurrentAccount()
        {
            nameBox.Text = profile.AccountName;
            idBox.Text = profile.AccountId;
            passwordBox.Password = profile.AccountPassword;
            enabledToggle.IsOn = profile.AccountEnabled;
            if (oneDragonBox is not null) oneDragonBox.Text = profile.BetterGiPlanText;
            RefreshPlanPicker(profile.AccountPlanId);
        }
        void FlushEditors()
        {
            profile.SetScriptJson(scriptBox.Text);
            if (plansBox is null) return;
            profile.SetPlansJson(plansBox.Text);
            RefreshPlanPickerAfterPlanEdit();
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
            FlushEditors();
            FlushAccountForm();
        }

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
            plansJson.LostFocus += (_, _) =>
            {
                try
                {
                    profile.SetPlansJson(plansJson.Text);
                    RefreshPlanPickerAfterPlanEdit();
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
                    profile.SetPlansJson(plansJson.Text);
                    RefreshPlanPickerAfterPlanEdit();
                    var uid = profile.AddPlan();
                    plansJson.Text = profile.GetPlansJson();
                    RefreshPlanPicker(uid);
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
                    profile.SetPlansJson(plansJson.Text);
                    var selected = (plansPicker.SelectedItem as ComboBoxItem)?.Tag as string;
                    if (string.IsNullOrEmpty(selected) || selected == profile.FixedPlanValue)
                    {
                        ShowError("请先选择要删除的计划表。");
                        return;
                    }
                    if (!profile.RemovePlan(selected))
                    {
                        ShowError("所选计划表不存在，请先保存当前 JSON 中的计划表。");
                        return;
                    }
                    plansJson.Text = profile.GetPlansJson();
                    RefreshPlanPicker(profile.AccountPlanId);
                    ClearError();
                }
                catch (InvalidDataException error)
                {
                    FailureLog.Write("mas.profile.plan-remove", error, level: FailureLog.Level.Info);
                    ShowError(error.Message);
                }
            };
        }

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
        content.Children.Add(nameBox);
        if (profile.HasAccountId) content.Children.Add(idBox);
        if (profile.UsesPassword) content.Children.Add(passwordBox);
        content.Children.Add(enabledToggle);
        if (planPicker is not null) content.Children.Add(planPicker);
        if (planButtons is not null) content.Children.Add(planButtons);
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
                ? $"保存时会按所选脚本路径写入脚本配置 {rootField}（完整程序路径），并同步所在目录到 Info.RootPath；插件专属字段可在脚本配置、账号或计划表 JSON 中编辑。"
                : $"保存时会把{rootTarget}写入脚本配置 {rootField}；插件专属字段可在脚本配置、账号或计划表 JSON 中编辑。";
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
        LoadCurrentAccount();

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
            Title = $"编辑 {component.DisplayName} 账号与计划",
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
                profile.SetScriptRootPath(MasProfile.ScriptValueFromScriptPath(task.ScriptPath, profile.Schema) ?? string.Empty);
                var json = profile.ToJson();
                MasProfile.ValidateJson(json);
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
            VM.AppendLog($"[MAS] 已更新本任务的加密账号与计划配置（{profile.AccountCount} 个账号）。");
            RefreshMasSummary(VM.SelectedTask);
        }
        else
        {
            RefreshMasSummary(VM.SelectedTask);
        }
    }
}
