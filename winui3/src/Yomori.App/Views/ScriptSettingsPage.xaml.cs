using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class ScriptSettingsPage : Page
{
    private const int PageSize = 48;
    private readonly Dictionary<string, string> _draft = new(StringComparer.Ordinal);
    private readonly List<(ScriptSettingField Field, FrameworkElement Row)> _controls = [];
    private IReadOnlyDictionary<string, ScriptSettingField> _fieldMap = new Dictionary<string, ScriptSettingField>();
    private IReadOnlyList<LaunchProject> _projects = [];
    private LaunchPresetLibrary? _library;
    private LaunchProject? _project;
    private ScriptSettingsInstallation? _installation;
    private ScriptSettingsCandidate? _candidate;
    private ScriptSettingSnapshot? _document;
    private CancellationTokenSource? _operation;
    private bool _syncing, _loaded, _busy, _hasRemote, _changing, _hasScriptTasks, _projectRemoved;
    private int _displayLimit = PageSize;

    public ScriptSettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        App.ViewModel.PropertyChanged += OnVmChanged;
        var latest = LaunchPresetStore.Library;
        if (!ReferenceEquals(latest, _library) && _draft.Count == 0)
            _library = latest;
        RefreshProjects();
        RefreshKeywordTasks(_project);
        if (ProjectInTaskScope) RenderForm();
        SyncButtons();
        if (ProjectInTaskScope && _candidate is { } file && _document is null && !_busy)
            _ = RunAsync(cancellation => ReadConfigAsync(file, cancellation));
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        App.ViewModel.PropertyChanged -= OnVmChanged;
        _operation?.Cancel();
        // Cache the explicit draft through navigation, not potentially hundreds of WinUI controls.
        Form.Children.Clear();
        _controls.Clear();
        if (_draft.Count == 0)
        {
            _document = null;
            _fieldMap = new Dictionary<string, ScriptSettingField>();
            FieldsPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_loaded && e.PropertyName is ("CanEdit" or "IsRunning" or null)) SyncButtons();
    }

    private void OnColumnsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 660;
        CatalogColumn.Width = narrow ? new(1, GridUnitType.Star) : new(226);
        EditorColumn.Width = narrow ? new(0) : new(1, GridUnitType.Star);
        CatalogRow.Height = narrow ? new(Math.Min(145, Math.Max(92, e.NewSize.Height * .32))) : new(1, GridUnitType.Star);
        EditorRow.Height = narrow ? new(1, GridUnitType.Star) : new(0);
        Columns.RowSpacing = narrow ? 8 : 0;
        Grid.SetRow(EditorPane, narrow ? 1 : 0);
        Grid.SetColumn(EditorPane, narrow ? 0 : 1);
    }

    private void OnProjectSearch(object sender, TextChangedEventArgs e)
    {
        if (_loaded) FilterProjects();
    }

    private bool ProjectInTaskScope => _project is { } project &&
        _projects.Any(p => string.Equals(p.Id, project.Id, StringComparison.OrdinalIgnoreCase));

    private static bool TaskUsesProject(TaskConfig task, LaunchProject project) => task.IsScriptTask &&
        ScriptSettingsTaskProjects.Matches(project.Id, task.ScriptProjectId, task.LaunchPresetId);

    private void RefreshProjects()
    {
        var catalog = ScriptSettingsCatalog.Projects(_library ?? LaunchPresetStore.Library);
        var tasks = App.ViewModel.Tasks;
        _hasScriptTasks = tasks.Any(t => t.IsScriptTask);
        var configured = ScriptSettingsTaskProjects.Collect(catalog.Select(p => p.Id),
            tasks.Select(t => (t.IsScriptTask, t.ScriptProjectId, t.LaunchPresetId)));
        _projects = catalog.Where(p => configured.Contains(p.Id))
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

        var selected = _projects.FirstOrDefault(p => string.Equals(p.Id, _project?.Id, StringComparison.OrdinalIgnoreCase));
        if (selected is not null)
        {
            _project = selected;
            SelectedProjectTitle.Text = selected.Name;
            if (_projectRemoved)
            {
                UpdateProjectContext();
                FieldsPanel.Visibility = _document is null ? Visibility.Collapsed : Visibility.Visible;
                Status("");
            }
            _projectRemoved = false;
        }
        else if (_project is not null)
        {
            _operation?.Cancel();
            _projectRemoved = _draft.Count > 0;
            SelectedProjectTitle.Text = "请选择脚本";
            if (_projectRemoved)
            {
                FieldsPanel.Visibility = Visibility.Collapsed;
                ContextText.Text = "上次编辑的脚本已不在任务编排中。草稿不会写入。";
            }
            else
            {
                _project = null;
                _installation = null;
                _candidate = null;
                _hasRemote = false;
                ContextText.Text = "";
                Sync(() =>
                {
                    InstallPicker.Items.Clear();
                    ConfigPicker.Items.Clear();
                });
                EmptyEditor();
            }
            Status("");
        }

        FilterProjects();
    }

    private void UpdateProjectContext() =>
        ContextText.Text = _hasRemote ? "包含远程通道任务。本页只修改明确选中的本机安装或本机配置文件。"
            : "保存前请先关闭脚本及其后台进程。多个任务若使用同一份配置，都会读取修改。";

    private void FilterProjects()
    {
        var words = ProjectSearch.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var hits = _projects.Where(p => words.All(w => $"{p.Name} {p.Game} {p.Id}".Contains(w, StringComparison.CurrentCultureIgnoreCase)))
            .ToArray();
        Sync(() =>
        {
            ProjectList.Items.Clear();
            ListViewItem? match = null;
            foreach (var project in hits)
            {
                var label = new StackPanel { Spacing = 2 };
                label.Children.Add(new TextBlock { Text = project.Name, TextTrimming = TextTrimming.CharacterEllipsis });
                var subtitle = new TextBlock { Text = project.Game, FontSize = 11, Opacity = .75, TextTrimming = TextTrimming.CharacterEllipsis };
                label.Children.Add(subtitle);
                var row = new ListViewItem { Tag = project, Content = label, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(row, $"{project.Name}，{project.Game}");
                AutomationProperties.SetAutomationId(row, "ScriptSettings.Project." + project.Id);
                ProjectList.Items.Add(row);
                if (string.Equals(project.Id, _project?.Id, StringComparison.OrdinalIgnoreCase)) match = row;
            }
            ProjectList.SelectedItem = match;
            ProjectCount.Text = _projects.Count == 0
                ? (_hasScriptTasks ? "已编排的脚本暂无可识别的适配项目" : "任务编排中还没有添加脚本")
                : hits.Length == 0 ? $"没有匹配项目（共 {_projects.Count} 项）" : $"{hits.Length} / {_projects.Count} 个已编排脚本";
        });
    }

    private async void OnProjectSelection(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _busy || _changing || ProjectList.SelectedItem is not ListViewItem { Tag: LaunchProject project }
            || string.Equals(project.Id, _project?.Id, StringComparison.OrdinalIgnoreCase)) return;
        await ChangeAsync(() => ScanAsync(project), FilterProjects);
    }

    private async void OnRescan(object sender, RoutedEventArgs e)
    {
        if (ProjectInTaskScope && _project is { } project && !_busy && !_changing)
            await ChangeAsync(() => ScanAsync(project));
    }

    private Task ScanAsync(LaunchProject project) => RunAsync(async cancellation =>
    {
        var vm = App.ViewModel;
        var tasks = vm.Tasks.Where(t => TaskUsesProject(t, project)).ToArray();
        if (tasks.Length == 0)
        {
            RefreshProjects();
            Status("该脚本已不在任务编排中。", InfoBarSeverity.Warning);
            return;
        }

        _project = project;
        RefreshKeywordTasks(project);
        _projectRemoved = false;
        _installation = null;
        _candidate = null;
        EmptyEditor();
        SelectedProjectTitle.Text = project.Name;

        var localChannels = vm.Config.Rdp.Channels.GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1 && RdpTargets.IsLocal(g.Single().Host))
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var paths = tasks.Where(t => string.IsNullOrEmpty(t.ChannelId) || localChannels.Contains(t.ChannelId))
            .Select(t => t.ScriptPath).ToArray();
        _hasRemote = tasks.Any(t => !string.IsNullOrEmpty(t.ChannelId) && !localChannels.Contains(t.ChannelId));
        var library = _library ?? LaunchPresetStore.Library;
        Sync(() =>
        {
            InstallPicker.Items.Clear();
            ConfigPicker.Items.Clear();
        });
        UpdateProjectContext();
        Status("正在查找本机安装……");
        var found = await Task.Run(() => ScriptSettingsCatalog.Installations(library, project, paths, cancellation), cancellation);
        if (!Alive(cancellation)) return;
        Sync(() =>
        {
            foreach (var target in found) InstallPicker.Items.Add(Choice(target, target.Label));
            InstallPicker.SelectedIndex = found.Count == 1 ? 0 : -1;
        });
        if (found.Count == 1) await DiscoverAsync(found[0], cancellation);
        else Status(found.Count > 1 ? "找到多份安装。请选择要修改的那一份。"
            : "没有找到本机安装。可选择现有脚本入口；还未安装时可从任务编排的脚本目录添加。");
    });

    private async void OnInstallationSelection(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _busy || _changing || InstallPicker.SelectedItem is not ComboBoxItem { Tag: ScriptSettingsInstallation install }
            || install == _installation) return;
        await ChangeAsync(() => RunAsync(cancellation => DiscoverAsync(install, cancellation)), () =>
            Sync(() => InstallPicker.SelectedItem = FindItem(InstallPicker, _installation)));
    }

    private async void OnPickInstallation(object sender, RoutedEventArgs e)
    {
        if (!ProjectInTaskScope || _project is not { } project || _busy || _changing) return;
        _changing = true;
        try
        {
            var path = await DialogHelper.PickOpenFileAsync(("程序", ".exe"), ("命令脚本", ".cmd"), ("批处理", ".bat"), ("Python", ".py"));
            if (path is null || !_loaded || _project != project) return;
            if (ScriptSettingsCatalog.FromEntry(path, "手动选择") is not { } selection
                || !ScriptSettingsCatalog.MatchesEntry(_library ?? LaunchPresetStore.Library, project, selection.Entry))
            {
                Status("入口文件不符合当前项目的适配记录。可改用「选择配置文件」，或检查是否选错了脚本。", InfoBarSeverity.Warning);
                return;
            }
            if (!await DiscardAsync()) return;
            Sync(() => SelectItem(InstallPicker, selection, selection.Label));
            await RunAsync(cancellation => DiscoverAsync(selection, cancellation));
        }
        finally { _changing = false; }
    }

    private async Task DiscoverAsync(ScriptSettingsInstallation selected, CancellationToken cancellation)
    {
        if (_project is not { } project) return;
        _installation = selected;
        _candidate = null;
        EmptyEditor();
        Sync(() => ConfigPicker.Items.Clear());
        Status("正在识别配置文件……");
        var found = await Task.Run(() => ScriptSettingsCatalog.Discover(project, selected, cancellation), cancellation);
        if (!Alive(cancellation)) return;
        var identified = found.Where(file => file.Preferred).Take(2).ToArray();
        Sync(() =>
        {
            foreach (var item in found) ConfigPicker.Items.Add(Choice(item, item.Label));
            if (identified.Length == 1) ConfigPicker.SelectedItem = FindItem(ConfigPicker, identified[0]);
        });
        if (identified.Length == 1)
        {
            await ReadConfigAsync(identified[0], cancellation);
            return;
        }

        Status(found.Count != 0 ? $"找到 {found.Count} 份配置。请选择脚本实际使用的文件或实例。"
            : "没有发现已有配置。请先在脚本里创建配置并退出，再重新查找；也可手动选择配置文件。");
    }

    private async void OnConfigSelection(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _busy || _changing || ConfigPicker.SelectedItem is not ComboBoxItem { Tag: ScriptSettingsCandidate selected }
            || selected == _candidate && _document is not null) return;
        await ChangeAsync(() => RunAsync(cancellation => ReadConfigAsync(selected, cancellation)), () =>
            Sync(() => ConfigPicker.SelectedItem = FindItem(ConfigPicker, _candidate)));
    }

    private async void OnPickConfig(object sender, RoutedEventArgs e)
    {
        if (!ProjectInTaskScope || _project is not { } project || _busy || _changing) return;
        _changing = true;
        try
        {
            var path = await DialogHelper.PickOpenFileAsync(ScriptSettingsCatalog.ConfigFilters);
            if (path is null || !_loaded || _project != project) return;
            if (ScriptSettingFiles.LocalPath(path, false) is not { } full || Path.GetDirectoryName(full) is not { } folder
                || !ScriptSettingFiles.EditablePath(Path.GetFileName(full)) || !CanUseManually(folder))
            {
                Status("不能编辑此文件。请选择本机脚本生成的用户配置，不要选择界面定义、模板或系统文件。", InfoBarSeverity.Warning);
                return;
            }
            var root = _installation?.Root ?? folder;
            var relative = Path.GetRelativePath(root, full);
            if (_installation is null || ScriptSettingFiles.Existing(root, relative) is null)
            {
                var approve = await DialogHelper.ShowMessageAsync("核对脚本的配置文件",
                    $"文件：{full}\n\n这不是已识别安装目录中的配置。只有确定是「{project.Name}」实际使用的文件，并已关闭该脚本时，才继续。",
                    "取消", "使用这份配置");
                if (approve != ContentDialogResult.Primary || !_loaded) return;
                root = folder;
                relative = Path.GetFileName(full);
            }
            if (!ScriptSettingFiles.EditablePath(relative))
            {
                Status("不编辑脚本资源、模板或其他非用户配置文件。", InfoBarSeverity.Warning);
                return;
            }
            if (!await DiscardAsync()) return;
            var data = new ScriptSettingsCandidate(root, relative, "手动选择");
            Sync(() => SelectItem(ConfigPicker, data, data.Label));
            await RunAsync(cancellation => ReadConfigAsync(data, cancellation));
        }
        finally { _changing = false; }
    }

    private static bool CanUseManually(string parent)
    {
        var blocked = new[] { ".ssh", ".codex", ".git", "system32", "credentials", "windows", "browser",
            "user data", "defaultuser0", "systemprofile" };
        return !parent.Split(Path.DirectorySeparatorChar).Any(s => blocked.Contains(s, StringComparer.OrdinalIgnoreCase));
    }

    private async void OnReload(object sender, RoutedEventArgs e)
    {
        if (ProjectInTaskScope && _candidate is { } file && !_changing && !_busy)
            await ChangeAsync(() => RunAsync(cancellation => ReadConfigAsync(file, cancellation)));
    }

    private async Task ReadConfigAsync(ScriptSettingsCandidate candidate, CancellationToken cancellation)
    {
        if (_project is not { } project) return;
        var install = _installation;
        _candidate = candidate;
        EmptyEditor();
        Status("正在读取选项……");
        var snapshot = await Task.Run(() => ScriptSettingsCatalog.Open(project, install, candidate), cancellation);
        if (!Alive(cancellation)) return;
        Display(snapshot);
        if (candidate.Method is "待核对的配置文件" or "手动选择")
            Status("请核对这是脚本实际使用的配置。通用编辑只显示可以识别的参数。");
        else if (snapshot.Document.Truncated)
            Status("配置项较多，当前仅显示可读取范围内的字段。", InfoBarSeverity.Warning);
        else if (snapshot.Fields.Count == 0)
            Status("这份配置没有可安全编辑的字段。可能需要先在脚本里初始化，或使用它的原设置界面。", InfoBarSeverity.Warning);
        else Status("");
    }

    private void Display(ScriptSettingSnapshot snapshot)
    {
        _document = snapshot;
        _fieldMap = snapshot.Fields.GroupBy(f => f.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        FieldsPanel.Visibility = Visibility.Visible;
        FileDetails.Text = $"{snapshot.Adapter} · {snapshot.RelativePath}\n{snapshot.Root}";
        Sync(() =>
        {
            FieldSearch.Text = "";
            FieldGroupPicker.Items.Clear();
            FieldGroupPicker.Items.Add("所有分组");
            foreach (var group in snapshot.Fields.Select(f => f.Group).Distinct(StringComparer.Ordinal))
                FieldGroupPicker.Items.Add(group);
            FieldGroupPicker.SelectedIndex = 0;
        });
        _displayLimit = PageSize;
        RenderForm();
    }

    private void EmptyEditor()
    {
        _draft.Clear();
        _document = null;
        _fieldMap = new Dictionary<string, ScriptSettingField>();
        FieldsPanel.Visibility = Visibility.Collapsed;
        Form.Children.Clear();
        _controls.Clear();
        SyncButtons();
    }

    private void OnFieldGroup(object sender, SelectionChangedEventArgs e) => ResetFormWindow();
    private void OnFieldSearch(object sender, TextChangedEventArgs e) => ResetFormWindow();
    private void OnMore(object sender, RoutedEventArgs e)
    {
        _displayLimit += PageSize;
        RenderForm();
    }

    private void ResetFormWindow()
    {
        if (!_loaded || _syncing) return;
        _displayLimit = PageSize;
        RenderForm();
    }

    private void RenderForm()
    {
        Form.Children.Clear();
        _controls.Clear();
        if (_document is null) return;
        var group = FieldGroupPicker.SelectedIndex > 0 ? FieldGroupPicker.SelectedItem as string : null;
        var terms = FieldSearch.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var filtered = _fieldMap.Values.Where(f => group is null || f.Group == group)
            .Where(f => terms.All(term => $"{f.Group} {f.Label} {f.Description}".Contains(term, StringComparison.CurrentCultureIgnoreCase)))
            .Take(_displayLimit + 1).ToArray();
        string? previous = null;
        foreach (var field in filtered.Take(_displayLimit))
        {
            if (field.Group != previous)
            {
                previous = field.Group;
                Form.Children.Add(new TextBlock
                {
                    Text = field.Group, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
                });
            }
            var row = new StackPanel { Spacing = 4 };
            var control = MakeEditor(field);
            AutomationProperties.SetName(control, $"{field.Group}，{field.Label}");
            AutomationProperties.SetAutomationId(control, "ScriptSettings.Option." +
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(field.Id)))[..16]);
            row.Children.Add(control);
            if (!string.IsNullOrWhiteSpace(field.Description))
                row.Children.Add(new TextBlock { Text = field.Description, Opacity = .75, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            _controls.Add((field, row));
            Form.Children.Add(row);
        }
        MoreButton.Visibility = filtered.Length > _displayLimit ? Visibility.Visible : Visibility.Collapsed;
        ApplyVisibility();
    }

    private FrameworkElement MakeEditor(ScriptSettingField field)
    {
        var value = Value(field);
        if (field.Kind == ScriptSettingKind.MultiChoice && field.Choices is { } multi)
        {
            var label = new TextBlock { Text = field.Label, TextWrapping = TextWrapping.Wrap };
            var button = new DropDownButton { Content = MultiCaption(value), HorizontalAlignment = HorizontalAlignment.Left };
            var layout = new StackPanel { Spacing = 4 };
            layout.Children.Add(label);
            layout.Children.Add(button);
            var active = ReadMulti(value);
            var panel = new StackPanel { Spacing = 4, MinWidth = 240 };
            var flyout = new Flyout
            {
                Content = new ScrollViewer { MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel },
            };
            flyout.Opening += (_, _) =>
            {
                panel.Children.Clear();
                active = ReadMulti(Value(field));
                foreach (var choice in multi)
                {
                    var cb = new CheckBox { Content = choice.Label, IsChecked = active.Contains(choice.Value) };
                    cb.Checked += (_, _) => Update(choice.Value, true);
                    cb.Unchecked += (_, _) => Update(choice.Value, false);
                    panel.Children.Add(cb);
                }
            };
            flyout.Closed += (_, _) => panel.Children.Clear();
            button.Flyout = flyout;
            return layout;

            void Update(string selected, bool on)
            {
                if (on) active.Add(selected);
                else active.Remove(selected);
                var updated = JsonSerializer.Serialize(multi.Where(c => active.Contains(c.Value)).Select(c => c.Value));
                button.Content = MultiCaption(updated);
                Record(field, active.SetEquals(ReadMulti(field.Value)) ? field.Value : updated);
            }
        }

        if (field.Kind == ScriptSettingKind.Boolean || field.TrueValue is not null && field.FalseValue is not null)
        {
            var yes = field.TrueValue ?? "true";
            var no = field.FalseValue ?? "false";
            var toggle = new ToggleSwitch { Header = field.Label, IsOn = value == yes, OnContent = "开启", OffContent = "关闭" };
            toggle.Toggled += (_, _) => Record(field, toggle.IsOn ? yes : no);
            return toggle;
        }

        if (field.Choices is { } choices)
        {
            var select = new ComboBox { Header = field.Label, HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var option in choices) select.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Value });
            select.SelectedItem = FindItem(select, value);
            select.SelectionChanged += (_, _) =>
            {
                if (select.SelectedItem is ComboBoxItem { Tag: string selected }) Record(field, selected);
            };
            return select;
        }

        var box = new TextBox
        {
            Header = field.Label, Text = value, MaxLength = ScriptSettingDocument.MaxTextLength,
            HorizontalAlignment = HorizontalAlignment.Stretch, IsSpellCheckEnabled = false,
        };
        box.TextChanged += (_, _) => Record(field, box.Text);
        return box;
    }

    private static string MultiCaption(string raw) => $"已选 {ReadMulti(raw).Count} 项";
    private static HashSet<string> ReadMulti(string raw)
    {
        try { return (JsonSerializer.Deserialize<string[]>(raw) ?? []).ToHashSet(StringComparer.Ordinal); }
        catch (JsonException)
        {
            FailureLog.Write("script-settings.selection-preview-invalid", level: FailureLog.Level.Warning);
            return new(StringComparer.Ordinal);
        }
    }

    private string Value(ScriptSettingField field) => _draft.GetValueOrDefault(field.Id, field.Value);

    private void Record(ScriptSettingField field, string value)
    {
        if (_busy || !_loaded || !_fieldMap.ContainsKey(field.Id)) return;
        if (value == field.Value) _draft.Remove(field.Id);
        else _draft[field.Id] = value;
        ApplyVisibility();
        SyncButtons();
    }

    private bool Applicable(ScriptSettingField field, int depth = 0) => depth <= 12 &&
        (field.Requires is null || field.Requires.All(rule =>
            _fieldMap.TryGetValue(rule.FieldId, out var parent) && Applicable(parent, depth + 1) && (rule.Multiple
                ? rule.Values.Any(ReadMulti(Value(parent)).Contains)
                : rule.Values.Contains(Value(parent), StringComparer.Ordinal))));

    private void ApplyVisibility()
    {
        foreach (var (field, row) in _controls) row.Visibility = Applicable(field) ? Visibility.Visible : Visibility.Collapsed;
        var blank = _controls.All(c => c.Row.Visibility == Visibility.Collapsed);
        NoFields.Visibility = blank ? Visibility.Visible : Visibility.Collapsed;
        NoFields.Text = _fieldMap.Count == 0 ? "没有可安全编辑的设置。不会覆盖无法识别的配置。"
            : "此筛选下没有可用设置。切换分组、清除搜索或展开对应的上层选项。";
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (!_busy && !_changing && _draft.Count > 0) await WriteAsync(restore: false);
    }

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (!ProjectInTaskScope || _busy || _changing || _document is null) return;
        _changing = true;
        try
        {
            var result = await DialogHelper.ShowMessageAsync("恢复上一份配置",
                "会用 Yomori 上次保存前的备份替换当前文件。未保存的修改不会保留，当前文件会成为新的备份。",
                "取消", "恢复");
            if (result == ContentDialogResult.Primary && _loaded) await WriteAsync(restore: true);
        }
        finally { _changing = false; }
    }

    private Task WriteAsync(bool restore) => RunAsync(async cancellation =>
    {
        if (_project is not { } project || _candidate is not { } candidate || _document is not { } doc) return;
        if (!ProjectInTaskScope || !App.ViewModel.Tasks.Any(t => TaskUsesProject(t, project)))
        {
            RefreshProjects();
            Status("该脚本已不在任务编排中，未写入配置。", InfoBarSeverity.Warning);
            return;
        }

        if (!App.ViewModel.CanEditScripts)
        {
            Status("任务正在运行或脚本正在更新，请等它结束再保存。", InfoBarSeverity.Warning);
            return;
        }
        var install = _installation;
        var active = _draft.Where(p => _fieldMap.TryGetValue(p.Key, out var field) && Applicable(field))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        if (!restore && active.Count == 0)
        {
            Status("没有可保存的修改。隐藏分支里的修改不会写入。", InfoBarSeverity.Warning);
            return;
        }
        using (var lease = ScriptTransferGate.TryEnterSettingsWrite())
        {
            if (lease is null)
            {
                Status("另一项脚本下载、更新或设置保存尚未完成。请稍后重试。", InfoBarSeverity.Warning);
                return;
            }
            await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (ScriptSettingsCatalog.IsRunning(install, project.Id)) throw new InvalidOperationException("脚本仍在运行。请先关闭它和后台进程。");
                ScriptSettingFiles.Save(doc, active, restore);
            }, cancellation);
        }
        _draft.Clear();
        _document = null; // Old offsets must not become editable again, even if readback fails.
        if (!Alive(cancellation)) return;
        try
        {
            var verified = await Task.Run(() => ScriptSettingsCatalog.Open(project, install, candidate), cancellation);
            if (!Alive(cancellation)) return;
            Display(verified);
            Status(restore ? "已恢复上一份配置；当前文件已作为备份保留。" : "已保存。脚本下次读取这份配置时使用修改。", InfoBarSeverity.Success);
        }
        catch (Exception ex) when (Handled(ex))
        {
            FailureLog.Write("script-settings.save-readback-failed", level: FailureLog.Level.Warning);
            EmptyEditor();
            Status("文件已保存，但无法重新读取。可检查脚本配置文件，或点「重新读取」。", InfoBarSeverity.Warning);
        }
    });

    private async Task ChangeAsync(Func<Task> action, Action? rejected = null)
    {
        _changing = true;
        try
        {
            if (await DiscardAsync()) await action();
            else rejected?.Invoke();
        }
        finally { _changing = false; }
    }

    private async Task<bool> DiscardAsync() => _draft.Count == 0 ||
        await DialogHelper.ShowMessageAsync("放弃未保存的修改？", "切换配置或重新读取会丢弃这份草稿。",
            "继续编辑", "放弃修改") == ContentDialogResult.Primary && _loaded;

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy || !_loaded) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _busy = true;
        SyncButtons();
        try { await action(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-settings.navigation-cancelled", handledRoute: true);
        }
        catch (Exception ex) when (Handled(ex))
        {
            // Do not log script settings, user paths, JSON snippets or decrypted secrets.
            FailureLog.Write("script-settings.operation-failed", level: FailureLog.Level.Warning);
            if (_loaded) Status(ErrorText(ex), InfoBarSeverity.Error);
        }
        finally
        {
            if (ReferenceEquals(_operation, operation)) _operation = null;
            _busy = false;
            if (_loaded) SyncButtons();
        }
    }

    private static bool Handled(Exception ex) => ScriptSettingFiles.IsFileError(ex)
        || ex is JsonException or InvalidOperationException or InvalidDataException or DecoderFallbackException or System.ComponentModel.Win32Exception;

    private static string ErrorText(Exception error) => error switch
    {
        JsonException => "脚本的配置结构无法读取。请检查文件格式，暂未改动配置。",
        DecoderFallbackException => "无法识别此配置的文本编码。支持 UTF-8 和带标记的 UTF-16。",
        InvalidDataException or InvalidOperationException => error.Message,
        _ => "无法访问脚本配置。请检查本机路径、文件权限，或退出正在占用它的脚本后重试。",
    };

    private void SyncButtons()
    {
        ProjectList.IsEnabled = !_busy;
        ProjectSearch.IsEnabled = !_busy;
        var canUseProject = !_busy && ProjectInTaskScope;
        SelectInstallButton.IsEnabled = ScanButton.IsEnabled = SelectFileButton.IsEnabled = canUseProject;
        InstallPicker.IsEnabled = canUseProject && InstallPicker.Items.Count > 0;
        ConfigPicker.IsEnabled = canUseProject && ConfigPicker.Items.Count > 0;
        ReloadButton.IsEnabled = canUseProject && _candidate is not null;
        FieldGroupPicker.IsEnabled = FieldSearch.IsEnabled = MoreButton.IsEnabled = Form.IsHitTestVisible = canUseProject;
        var writable = canUseProject && _document is not null && App.ViewModel.CanEditScripts && !ScriptTransferGate.Busy;
        SaveButton.IsEnabled = writable && _draft.Keys.Any(k => _fieldMap.TryGetValue(k, out var field) && Applicable(field));
        BackupButton.IsEnabled = writable && _document!.HasBackup;
        SyncKeywordControls();
        BusyRing.IsActive = _busy;
        SaveButton.Content = _draft.Count == 0 ? "保存修改" : $"保存修改 ({_draft.Count})";
    }

    private bool Alive(CancellationToken cancellation) => _loaded && !cancellation.IsCancellationRequested;

    private void Status(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = message.Length > 0;
    }

    private void Sync(Action action)
    {
        var previous = _syncing;
        _syncing = true;
        try { action(); }
        finally { _syncing = previous; }
    }

    private static ComboBoxItem Choice(object item, string label) =>
        new() { Tag = item, Content = label, HorizontalContentAlignment = HorizontalAlignment.Stretch };

    private static ComboBoxItem? FindItem(ComboBox picker, object? item) =>
        picker.Items.OfType<ComboBoxItem>().FirstOrDefault(row => Equals(row.Tag, item));

    private static void SelectItem(ComboBox picker, object item, string label)
    {
        var choice = FindItem(picker, item);
        if (choice is null) picker.Items.Add(choice = Choice(item, label));
        picker.SelectedItem = choice;
    }
}
