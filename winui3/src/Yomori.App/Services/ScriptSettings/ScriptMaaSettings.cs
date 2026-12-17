using System.Globalization;
using System.Text.Json;
using static Yomori.Services.ScriptProjectInterface;

namespace Yomori.Services;

internal sealed class ScriptMaaSettings
{
    private readonly ScriptSettingDocument _document;
    private readonly ScriptProjectInterface? _schema;
    private readonly Dictionary<string, ScriptSettingField> _lookup;
    private readonly List<ScriptSettingField> _result = [];
    private string _controller = "", _resource = "";
    private bool _stableCases;
    private readonly bool _maaEnd;
    private readonly bool _maaBbb;
    private static readonly string[] MfwInternal = ["PreTask", "Controller", "Resource", "Post-Action"];

    internal ScriptMaaSettings(ScriptSettingDocument document, ScriptProjectInterface? schema, bool maaEnd = false, bool maaBbb = false)
    {
        _document = document;
        _schema = schema;
        _maaEnd = maaEnd && schema?.ProjectName == "MaaEnd";
        _maaBbb = maaBbb;
        _lookup = document.Fields.ToDictionary(f => f.Id, StringComparer.Ordinal);
    }

    internal (string Adapter, IReadOnlyList<ScriptSettingField> Fields)? Project(JsonElement root, string frontend)
    {
        if (Pick(root, "TaskItems").ValueKind == JsonValueKind.Array)
        {
            Mfaa(root);
            return ("MFAAvalonia", _result);
        }
        if (Pick(root, "instances").ValueKind == JsonValueKind.Array &&
            (frontend == "mxu" || Pick(root, "lastActiveInstanceId").ValueKind == JsonValueKind.String))
        {
            Mxu(root);
            return ("MXU", _result);
        }
        if (Pick(root, "tasks").ValueKind == JsonValueKind.Array && frontend == "mfw" && Pick(root, "item_id").ValueKind != JsonValueKind.Undefined)
        {
            Mfw(root);
            return ("MFW-PyQt6", _result);
        }
        return null;
    }

    private void Mfaa(JsonElement root)
    {
        _stableCases = Integer(Pick(root, "OptionStorageVersion"), 0) >= 2;
        _controller = String(Pick(root, "CurrentControllerName"));
        _resource = String(Pick(root, "Resource"));
        var taskNumber = 0;
        foreach (var task in Pick(root, "TaskItems").EnumerateArray().Take(1024))
        {
            var path = new[] { "TaskItems", Index(taskNumber++) };
            var name = String(Pick(task, "name"));
            if (name.Length == 0) continue;
            var group = TaskTitle(name, path[^1]);
            AddToggle([.. path, "default_check"], group, "启用任务");
            MfaaOptions(Pick(task, "option"), [.. path, "option"], group, [], 0);
        }
        foreach (var section in new[] { "ResourceOptionItems", "GlobalOptionItems", "ControllerOptionItems" })
        {
            var options = Pick(root, section);
            if (options.ValueKind == JsonValueKind.Object)
                foreach (var item in options.EnumerateObject())
                    MfaaOptions(item.Value, [section, item.Name], "配置 · " + item.Name, [], 0);
            else
                MfaaOptions(options, [section], "配置 · " + (_resource.Length == 0 ? "全局" : _resource), [], 0);
        }
    }

    private void MfaaOptions(JsonElement options, string[] path, string group, IReadOnlyList<ScriptSettingCondition> inherited, int depth)
    {
        if (_schema is null || options.ValueKind != JsonValueKind.Array || depth > 10 || _result.Count > 8192) return;
        var index = 0;
        foreach (var option in options.EnumerateArray().Take(512))
        {
            string[] address = [.. path, Index(index++)];
            var name = String(Pick(option, "name"));
            if (!Definition(name, out var definition)) continue;
            var kind = Kind(definition);
            var title = _schema.Label(Pick(definition, "label"), name);
            var help = _schema.Label(Pick(definition, "description"), "", 420);
            var cases = Cases(definition);
            ScriptSettingField? controlling = null;
            var storesIndices = false;
            if (kind is "select" or "switch")
            {
                var stable = Find([.. address, "selected_case"]);
                var legacy = Find([.. address, "index"]);
                var defaultCase = DefaultCase(cases, definition);
                if (stable is { Kind: ScriptSettingKind.Text })
                {
                    var mirrors = legacy is { Kind: ScriptSettingKind.Integer }
                        ? new[] { new ScriptSettingMirror(legacy.Offset, legacy.Length,
                            cases.Where(c => c.Name.Length > 0).GroupBy(c => c.Name, StringComparer.Ordinal)
                                .ToDictionary(g => g.Key, g => Index(g.First().Index), StringComparer.Ordinal)) } : null;
                    controlling = Choice(stable with { Mirrors = mirrors }, cases, kind, false, group, title, help, inherited);
                }
                else if (legacy is { Kind: ScriptSettingKind.Integer })
                {
                    storesIndices = true;
                    controlling = Choice(legacy, cases, kind, true, group, title, help, inherited);
                }
                else if (defaultCase is { } initial && Pick(option, "index").ValueKind == JsonValueKind.Undefined &&
                    Pick(option, "selected_case").ValueKind == JsonValueKind.Undefined)
                {
                    storesIndices = !_stableCases;
                    var key = storesIndices ? "index" : "selected_case";
                    var initialValue = storesIndices ? Index(initial.Index) : initial.Name;
                    var generated = Insert(address, key, storesIndices ? ScriptSettingKind.Integer : ScriptSettingKind.Text, initialValue);
                    if (generated is not null)
                        controlling = Choice(generated, cases, kind, storesIndices, group, title, help, inherited);
                }
            }
            else if (kind == "checkbox")
            {
                var field = Find([.. address, "selected_cases"]);
                if (field is null && Pick(option, "selected_cases").ValueKind == JsonValueKind.Undefined)
                    field = Insert(address, "selected_cases", ScriptSettingKind.MultiChoice,
                        JsonSerializer.Serialize(Strings(Pick(definition, "default_case")).Where(x => cases.Any(c => c.Name == x))));
                controlling = Multi(field, definition, cases, group, title, help, inherited);
            }
            else if (kind is "input" or "hotkey")
            {
                var input = Pick(option, "data");
                AddInputs(definition, [.. address, "data"], input, group, title, inherited,
                    input.ValueKind == JsonValueKind.Undefined ? address : null);
            }

            var sub = Pick(option, "sub_options");
            if (sub.ValueKind != JsonValueKind.Array) continue;
            if (kind == "checkbox")
            {
                var nested = 0;
                foreach (var child in sub.EnumerateArray().Take(512))
                {
                    var caseName = String(Pick(child, "name"));
                    string[] subPath = [.. address, "sub_options", Index(nested++), "sub_options"];
                    if (controlling is not null && cases.Any(c => c.Name == caseName))
                        MfaaOptions(Pick(child, "sub_options"), subPath, group,
                            [.. inherited, new(controlling.Id, [caseName], true)], depth + 1);
                }
            }
            else if (controlling is not null)
            {
                // The shell stores the currently active branch, not a separate complete draft for each case.
                // As soon as a choice changes, hide the old branch; the new one is initialized by the shell.
                MfaaOptions(sub, [.. address, "sub_options"], group,
                    [.. inherited, new(controlling.Id, [controlling.Value], false)], depth + 1);
            }
            else
            {
                // Unknown parent/ambiguous stored choice: do not expose hidden settings as if they were active.
                continue;
            }
        }
    }

    private void Mxu(JsonElement root)
    {
        var i = 0;
        var allInstances = Pick(root, "instances");
        var current = String(Pick(root, "lastActiveInstanceId"));
        if (_maaEnd) MxuAppSettings(Pick(root, "settings"), allInstances, current);
        foreach (var instance in allInstances.EnumerateArray().Take(128))
        {
            var address = new[] { "instances", Index(i++) };
            _controller = String(Pick(instance, "controllerName"));
            _resource = String(Pick(instance, "resourceName"));
            var name = String(Pick(instance, "name"));
            if (name.Length == 0) name = "配置 " + i;
            if (_maaEnd && current.Length > 0 && String(Pick(instance, "id")) == current) name += "（当前实例）";
            var tasks = Pick(instance, "tasks");
            if (tasks.ValueKind != JsonValueKind.Array) continue;
            var t = 0;
            foreach (var task in tasks.EnumerateArray().Take(1024))
            {
                string[] path = [.. address, "tasks", Index(t++)];
                var taskName = String(Pick(task, "taskName"));
                if (taskName.Length == 0) continue;
                var group = name + " · " + TaskTitle(taskName, path[^1]);
                var active = Find([.. path, "enabledByController", _controller]);
                if (active is { Kind: ScriptSettingKind.Boolean })
                {
                    if (_maaEnd && Find([.. path, "enabled"]) is { Kind: ScriptSettingKind.Boolean } fallback)
                        _result.Add(active with { Group = group, Label = "启用任务（当前控制方式）",
                            Mirrors = [new(fallback.Offset, fallback.Length, new Dictionary<string, string>(StringComparer.Ordinal)
                                { ["true"] = "true", ["false"] = "false" })] });
                    else AddToggle(active.Path, group, "启用任务（当前控制方式）");
                }
                else AddToggle([.. path, "enabled"], group, "启用任务");
                MxuOptions(Pick(task, "optionValues"), [.. path, "optionValues"], group,
                    _schema?.TaskOptions.GetValueOrDefault(taskName));
            }
        }

        _controller = _resource = ""; // Global settings must not inherit the last enumerated instance.
        MxuOptions(Pick(root, "globalOptionValues"), ["globalOptionValues"], "全局配置", _schema?.GlobalOptions);
    }

    private void MxuOptions(JsonElement values, string[] path, string group, IReadOnlyCollection<string>? roots)
    {
        if (_schema is null || values.ValueKind != JsonValueKind.Object) return;
        var start = _result.Count;
        var candidates = values.EnumerateObject().Take(1024).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        if (_maaEnd && roots is not null)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in roots) Include(root, 0);

            void Include(string key, int depth)
            {
                if (depth > 10 || visited.Count >= 512 || !visited.Add(key) || !Definition(key, out var def)) return;
                // Generate defaults for declared task/global options only; do not invent runtime scan results.
                candidates.Add(key);
                var choices = Pick(def, "cases");
                if (choices.ValueKind == JsonValueKind.Array)
                    foreach (var item in choices.EnumerateArray().Take(180))
                        foreach (var child in Strings(Pick(item, "option")).Take(128)) Include(child, depth + 1);
            }
        }

        foreach (var key in candidates)
        {
            if (!Definition(key, out var definition)) continue;
            var option = Pick(values, key);
            var kind = Kind(definition);
            var persistedType = String(Pick(option, "type"));
            if (persistedType.Length > 0 && persistedType != kind) continue;
            string[] address = [.. path, key];
            var title = _schema.Label(Pick(definition, "label"), key);
            var help = _schema.Label(Pick(definition, "description"), "", 420);
            var cases = Cases(definition);
            var absent = _maaEnd && option.ValueKind == JsonValueKind.Undefined;

            if (kind is "select" or "switch")
            {
                var field = Find([.. address, "caseName"]) ?? Find([.. address, "value"]);
                if (field is null && absent && DefaultCase(cases, definition) is { } initial)
                {
                    var initialValue = kind == "switch" ? SwitchValue(initial.Name) : initial.Name;
                    if (initialValue is not null)
                        field = InsertMxu(path, key, kind, [], kind == "switch" ? "value" : "caseName",
                            kind == "switch" ? ScriptSettingKind.Boolean : ScriptSettingKind.Text, initialValue);
                }
                if (field is not null) Choice(field, cases, kind, false, group, title, help, []);
            }
            else if (kind == "checkbox")
            {
                var initial = JsonSerializer.Serialize(Strings(Pick(definition, "default_case")).Where(x => cases.Any(c => c.Name == x)));
                var multi = Find([.. address, "caseNames"]) ?? (absent
                    ? InsertMxu(path, key, kind, [], "caseNames", ScriptSettingKind.MultiChoice, initial) : null);
                Multi(multi, definition, cases, group, title, help, []);
            }
            else if (kind is "input" or "hotkey")
            {
                if (absent) MxuDefaultInputs(definition, path, key, kind, group, title);
                else AddInputs(definition, [.. address, "values"], Pick(option, "values"), group, title, []);
            }
        }

        // MXU persists nested options in one flat table. Reattach unambiguous PI branch relationships
        // so a stored value from an inactive branch is not edited as though it were currently effective.
        var dependencies = new Dictionary<string, List<ScriptSettingCondition>>(StringComparer.Ordinal);
        foreach (var parent in _result.Skip(start))
        {
            if (parent.Choices is null || parent.Path.Length <= path.Length ||
                !Definition(parent.Path[path.Length], out var definition)) continue;
            var cases = Pick(definition, "cases");
            if (cases.ValueKind != JsonValueKind.Array) continue;
            var relevant = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var item in cases.EnumerateArray())
            {
                var raw = String(Pick(item, "name"));
                var serialized = parent.Kind == ScriptSettingKind.Boolean ? SwitchValue(raw) : raw;
                if (serialized is null || !parent.Choices.Any(choice => choice.Value == serialized)) continue;
                foreach (var child in Strings(Pick(item, "option")).Take(128))
                {
                    if (!relevant.TryGetValue(child, out var choices)) relevant.Add(child, choices = new(StringComparer.Ordinal));
                    choices.Add(serialized);
                }
            }
            foreach (var (child, allowed) in relevant)
            {
                if (!dependencies.TryGetValue(child, out var conditions)) dependencies.Add(child, conditions = []);
                conditions.Add(new(parent.Id, allowed.ToArray(), parent.Kind == ScriptSettingKind.MultiChoice));
            }
        }
        for (var i = _result.Count - 1; i >= start; i--)
        {
            var child = _result[i];
            if (child.Path.Length <= path.Length || roots?.Contains(child.Path[path.Length], StringComparer.Ordinal) == true ||
                !dependencies.TryGetValue(child.Path[path.Length], out var requirements)) continue;
            if (requirements.Count == 1) _result[i] = child with { Requires = requirements };
            else _result.RemoveAt(i); // Multiple parents can encode different scope rules; leave these to native MXU.
        }
    }

    private void MxuAppSettings(JsonElement settings, JsonElement instances, string current)
    {
        if (settings.ValueKind != JsonValueKind.Object) return;
        const string group = "MaaEnd · 应用与启动";
        var profiles = new List<ScriptSettingChoice> { new("", "不自动运行") };
        foreach (var instance in instances.EnumerateArray().Take(128))
        {
            var id = String(Pick(instance, "id"));
            if (id.Length == 0 || id.Length > 128 || profiles.Any(p => p.Value == id)) continue;
            var name = SafeLabel(String(Pick(instance, "name")));
            if (name.Length == 0) name = "实例 " + profiles.Count;
            profiles.Add(new(id, id == current ? name + "（当前实例）" : name));
        }
        var launch = Find(["settings", "autoStartInstanceId"]);
        if (launch is null && Pick(settings, "autoStartInstanceId").ValueKind == JsonValueKind.Undefined)
            launch = Insert(["settings"], "autoStartInstanceId", ScriptSettingKind.Text, "");
        if (launch is { Kind: ScriptSettingKind.Text } && profiles.Any(p => p.Value == launch.Value))
        {
            _result.Add(launch with { Group = group, Label = "启动时执行的 MaaEnd 实例", Choices = profiles,
                Description = "保存实例 ID。这里不会启动 MaaEnd 或执行任务。" });
            var autorun = Find(["settings", "autoRunOnLaunch"]);
            if (autorun is null && Pick(settings, "autoRunOnLaunch").ValueKind == JsonValueKind.Undefined)
                autorun = Insert(["settings"], "autoRunOnLaunch", ScriptSettingKind.Boolean, "false");
            if (autorun is { Kind: ScriptSettingKind.Boolean })
                _result.Add(autorun with { Group = group, Label = "手动打开 MaaEnd 时也自动执行",
                    Requires = [new(launch.Id, profiles.Where(p => p.Value.Length > 0).Select(p => p.Value).ToArray(), false)] });
        }
        MxuAppChoice("theme", "界面主题", [new("system", "跟随系统"), new("light", "浅色"), new("dark", "深色")]);
        MxuAppChoice("language", "界面语言", [new("system","跟随系统"),new("zh-CN","简体中文"),new("zh-TW","繁體中文"),
            new("en-US","English"),new("ja-JP","日本語"),new("ko-KR","한국어")]);
        MxuAppChoice("screenshotFrameRate", "实时截图帧率", [new("unlimited","不限"),new("5","5 帧/秒"),
            new("1","1 帧/秒"),new("0.2","5 秒一帧"),new("0.033","约 30 秒一帧")]);
        AddToggle(["settings", "showOptionPreview"], group, "显示任务设置预览");
        AddToggle(["settings", "minimizeToTray"], group, "关闭时最小化到托盘");
        AddToggle(["settings", "confirmBeforeDelete"], group, "删除前二次确认");

        void MxuAppChoice(string key, string caption, ScriptSettingChoice[] choices)
        {
            if (Find(["settings", key]) is { Kind: ScriptSettingKind.Text } field && choices.Any(c => c.Value == field.Value))
                _result.Add(field with { Group = group, Label = caption, Choices = choices });
        }
    }

    private ScriptSettingField? InsertMxu(string[] map, string option, string type, string[] inside, string key,
        ScriptSettingKind kind, string value)
    {
        if (!_document.JsonObjects.TryGetValue(ScriptSettingDocument.Pointer(map), out var location)) return null;
        string[] localPath = [option, .. inside];
        return ScriptSettingDocument.Field([.. map, .. localPath, key], kind, ScriptSettingStorage.Json, value, location.Offset, 0)
            with { Insertion = new(location.Offset, location.HasProperties, key)
                { Parents = localPath, Metadata = [([option, "type"], JsonSerializer.Serialize(type))] } };
    }

    private void MxuDefaultInputs(JsonElement definition, string[] path, string option, string kind, string group, string title)
    {
        if (_schema is null) return;
        var descriptions = Pick(definition, kind == "hotkey" ? "hotkeys" : "inputs");
        if (descriptions.ValueKind != JsonValueKind.Array) return;
        foreach (var input in descriptions.EnumerateArray().Take(48))
        {
            var key = String(Pick(input, "name"));
            var initial = String(Pick(input, "default"));
            if (key.Length == 0 || ScriptSettingDocument.Protected(key) || True(Pick(input, "password")) ||
                !ScriptSettingDocument.Displayable(initial)) continue;
            var field = InsertMxu(path, option, kind, ["values"], key, ScriptSettingKind.Text, initial);
            if (field is not null)
                _result.Add(field with
                {
                    Group = group, Label = title + " · " + _schema.Label(Pick(input, "label"), key),
                    Description = _schema.Label(Pick(input, "description"), "", 420), Verify = Validator(input),
                });
        }
    }

    private void Mfw(JsonElement root)
    {
        var tasks = Pick(root, "tasks");
        foreach (var item in tasks.EnumerateArray())
        {
            var native = String(Pick(item, "item_id"));
            if (native == "Controller") _controller = String(Pick(Pick(item, "task_option"), "controller_type"));
            if (native == "Resource") _resource = String(Pick(Pick(item, "task_option"), "resource"));
        }
        var i = 0;
        foreach (var task in tasks.EnumerateArray().Take(1024))
        {
            var path = new[] { "tasks", Index(i++) };
            var id = String(Pick(task, "item_id"));
            var name = String(Pick(task, "name"));
            if (MfwInternal.Contains(id, StringComparer.Ordinal))
            {
                if (id == "Resource") MfwOptions(Pick(Pick(task, "task_option"), "setting_options"),
                    [.. path, "task_option", "setting_options"], "全局配置", 0);
                continue;
            }
            if (name.Length == 0) continue;
            var group = TaskTitle(name, path[^1]);
            AddToggle([.. path, "is_checked"], group, "启用任务");
            MfwOptions(Pick(task, "task_option"), [.. path, "task_option"], group, 0);
        }
        if (!tasks.EnumerateArray().Any(t =>
            Pick(Pick(t, "task_option"), "setting_options").ValueKind == JsonValueKind.Object))
            MfwOptions(Pick(root, "global_options"), ["global_options"], "全局配置", 0);
    }

    private void MfwOptions(JsonElement options, string[] path, string group, int depth)
    {
        if (_schema is null || depth > 8 || options.ValueKind != JsonValueKind.Object) return;
        foreach (var entry in options.EnumerateObject().Take(512))
            MfwOption(entry.Name, entry.Value, [.. path, entry.Name], group, depth, [], allowHidden: false);
    }

    private sealed record MfwBranch(string Case, string Child, string[] Address, JsonElement Payload)
    {
        public bool Hidden => True(Pick(Payload, "hidden"));
    }

    private void MfwOption(string name, JsonElement option, string[] address, string group, int depth,
        IReadOnlyList<ScriptSettingCondition> requirements, bool allowHidden)
    {
        if (_schema is null || depth > 8 || !Definition(name, out var definition) ||
            !allowHidden && True(Pick(option, "hidden"))) return;
        var kind = Kind(definition);
        var inner = Pick(option, "value");
        string[] valueAddress = inner.ValueKind != JsonValueKind.Undefined ? [.. address, "value"] : address;
        var value = inner.ValueKind != JsonValueKind.Undefined ? inner : option;
        var title = _schema.Label(Pick(definition, "label"), name);
        var help = _schema.Label(Pick(definition, "description"), "", 420);
        var cases = Cases(definition);
        var modern = Pick(option, "branches");
        var legacy = Pick(option, "children");
        var branchKey = modern.ValueKind == JsonValueKind.Object ? "branches" : "children";
        var branches = modern.ValueKind == JsonValueKind.Object ? modern : legacy;
        var branching = branches.ValueKind == JsonValueKind.Object || cases.Any(c => c.HasChildren);

        if (kind is "input" or "hotkey")
        {
            AddInputs(definition, valueAddress, value, group, title, requirements);
            return;
        }
        if (kind is not ("select" or "switch" or "checkbox") || Find(valueAddress) is not { } controller) return;
        if (!branching)
        {
            if (kind == "checkbox") Multi(controller, definition, cases, group, title, help, requirements);
            else Choice(controller, cases, kind, false, group, title, help, requirements);
            return;
        }
        if (!_maaBbb || branches.ValueKind != JsonValueKind.Object) return;

        var stored = new List<MfwBranch>();
        var totalExpected = 0;
        var groupedOnly = true;
        var outerAccounted = new HashSet<string>(StringComparer.Ordinal);
        var foundAddresses = new HashSet<string>(StringComparer.Ordinal);
        var defs = Pick(definition, "cases");
        if (defs.ValueKind != JsonValueKind.Array) return;
        foreach (var entry in defs.EnumerateArray().Take(180))
        {
            var optionCase = String(Pick(entry, "name"));
            var groupObj = Pick(branches, optionCase);
            var countInGroup = 0;
            var childIndex = 0;
            foreach (var child in Strings(Pick(entry, "option")).Take(128))
            {
                var nth = childIndex++;
                totalExpected++;
                var synthetic = $"{name}_child_{optionCase}_{child}_{nth}";
                foreach (var key in new[] { synthetic, child })
                {
                    if (Pick(groupObj, key) is { ValueKind: not JsonValueKind.Undefined } nested)
                    {
                        Add(optionCase, child, [.. address, branchKey, optionCase, key], nested);
                        outerAccounted.Add(optionCase);
                        countInGroup++;
                        break;
                    }
                    if (Pick(branches, key) is { ValueKind: not JsonValueKind.Undefined } flat)
                    {
                        Add(optionCase, child, [.. address, branchKey, key], flat);
                        outerAccounted.Add(key);
                        groupedOnly = false;
                        break;
                    }
                }
            }
            if (groupObj.ValueKind == JsonValueKind.Object)
            {
                if (groupObj.EnumerateObject().Count() != countInGroup)
                    groupedOnly = false; // Unknown child might still affect native execution.
                else if (countInGroup == 0) outerAccounted.Add(optionCase); // An explicitly empty branch is harmless.
            }
        }

        void Add(string ownerCase, string childName, string[] childAddress, JsonElement node)
        {
            if (!foundAddresses.Add(ScriptSettingDocument.Pointer(childAddress))) { groupedOnly = false; return; }
            stored.Add(new(ownerCase, childName, childAddress, node.Clone()));
        }

        string BranchValue(string name) => controller.Kind == ScriptSettingKind.Boolean ? SwitchValue(name) ?? "" : name;
        bool Selected(string serialized, string branch) => controller.Kind == ScriptSettingKind.MultiChoice
            ? (JsonSerializer.Deserialize<string[]>(serialized) ?? []).Contains(branch, StringComparer.Ordinal)
            : serialized == BranchValue(branch);

        // The MFW runner reads every branch and ignores only values marked hidden. Changing
        // the value alone can run the wrong branch. Only a complete grouped tree is rewritable.
        var canWrite = groupedOnly && stored.Count > 0 && stored.Count == totalExpected &&
            outerAccounted.Count == branches.EnumerateObject().Count() &&
            !(modern.ValueKind == JsonValueKind.Object && legacy.ValueKind == JsonValueKind.Object) &&
            stored.All(child => child.Hidden != Selected(controller.Value, child.Case)
                && CanHideMfwChild(child));
        ScriptSettingField? rendered = null;
        if (canWrite)
        {
            rendered = kind == "checkbox" ? Multi(controller, definition, cases, group, title, help, requirements)
                : Choice(controller, cases, kind, false, group, title, help, requirements);
            if (rendered is not null)
            {
                rendered = rendered with { WriteEffects = candidate => MfwVisibilityEffects(stored, branch => Selected(candidate, branch)) };
                _result[^1] = rendered;
            }
        }
        foreach (var child in stored)
        {
            if (rendered is null)
            {
                if (!child.Hidden && Selected(controller.Value, child.Case))
                    MfwOption(child.Child, child.Payload, child.Address, group, depth + 1, requirements, false);
                continue;
            }
            var active = controller.Kind == ScriptSettingKind.MultiChoice ? child.Case : BranchValue(child.Case);
            MfwOption(child.Child, child.Payload, child.Address, group, depth + 1,
                [.. requirements, new(rendered.Id, [active], controller.Kind == ScriptSettingKind.MultiChoice)], true);
        }
    }

    private bool CanHideMfwChild(MfwBranch child)
    {
        var hidden = Pick(child.Payload, "hidden");
        if (hidden.ValueKind != JsonValueKind.Undefined)
            return Find([.. child.Address, "hidden"]) is { Kind: ScriptSettingKind.Boolean };
        return IsMfwWrapper(child.Payload)
            ? _document.JsonObjects.ContainsKey(ScriptSettingDocument.Pointer(child.Address))
            : _document.JsonSpans.ContainsKey(ScriptSettingDocument.Pointer(child.Address));
    }

    private static bool IsMfwWrapper(JsonElement payload) => Pick(payload, "value").ValueKind != JsonValueKind.Undefined ||
        Pick(payload, "branches").ValueKind == JsonValueKind.Object || Pick(payload, "children").ValueKind == JsonValueKind.Object;

    private IEnumerable<ScriptSettingWriteEffect> MfwVisibilityEffects(IEnumerable<MfwBranch> branches, Func<string, bool> active)
    {
        foreach (var child in branches)
        {
            var hidden = !active(child.Case);
            if (hidden == child.Hidden) continue;
            var token = hidden ? "true" : "false";
            if (Find([.. child.Address, "hidden"]) is { Kind: ScriptSettingKind.Boolean } flag)
            {
                yield return new(flag.Offset, flag.Length, token);
                continue;
            }
            var path = ScriptSettingDocument.Pointer(child.Address);
            if (IsMfwWrapper(child.Payload) && _document.JsonObjects.TryGetValue(path, out var wrapper))
            {
                yield return new(wrapper.Offset, 0, token, new(wrapper.Offset, wrapper.HasProperties, "hidden"));
                continue;
            }
            // Active inputs may be stored without the wrapper. Keep the original JSON value
            // byte-for-byte as the wrapped value so the other branch retains its user parameters.
            if (_document.JsonSpans.TryGetValue(path, out var raw))
                yield return new(raw.Offset, raw.Length, "{\"value\":" + child.Payload.GetRawText() + ",\"hidden\":" + token + "}");
        }
    }

    private void AddInputs(JsonElement definition, string[] address, JsonElement value, string group, string title,
        IReadOnlyList<ScriptSettingCondition> conditions, string[]? absentDataParent = null)
    {
        var descriptions = Pick(definition, Kind(definition) == "hotkey" ? "hotkeys" : "inputs");
        if (descriptions.ValueKind != JsonValueKind.Array || _schema is null) return;
        foreach (var item in descriptions.EnumerateArray().Take(48))
        {
            var key = String(Pick(item, "name"));
            if (key.Length == 0 || ScriptSettingDocument.Protected(key) || True(Pick(item, "password"))) continue;
            var description = _schema.Label(Pick(item, "description"), "", 420);
            var label = _schema.Label(Pick(item, "label"), key);
            ScriptSettingField? field;
            if (value.ValueKind == JsonValueKind.Object || absentDataParent is not null)
            {
                field = Find([.. address, key]);
                if (field is null && Pick(value, key).ValueKind == JsonValueKind.Undefined &&
                    (value.ValueKind == JsonValueKind.Object || absentDataParent is not null))
                {
                    var initial = String(Pick(item, "default"));
                    if (!ScriptSettingDocument.Displayable(initial)) continue;
                    field = Insert(absentDataParent ?? address, key, ScriptSettingKind.Text, initial,
                        absentDataParent is null ? null : address[^1]);
                }
            }
            else if (descriptions.GetArrayLength() == 1)
                field = Find(address);
            else field = null;
            if (field is { Kind: ScriptSettingKind.Text or ScriptSettingKind.Integer or ScriptSettingKind.Number })
                _result.Add(field with { Group = group, Label = title + " · " + label, Description = description,
                    Verify = Validator(item), Requires = conditions });
        }
    }

    private bool Definition(string name, out JsonElement definition)
    {
        definition = default;
        return _schema is not null && name.Length is > 0 and <= 256 && !name.StartsWith('_') &&
            !ScriptSettingDocument.Protected(name) &&
            _schema.Options.TryGetValue(name, out definition) && definition.ValueKind == JsonValueKind.Object &&
            Available(definition, _controller, _resource);
    }

    private ScriptSettingField? Choice(ScriptSettingField field, Case[] cases, string kind, bool indexed, string group,
        string title, string help, IReadOnlyList<ScriptSettingCondition> requirements)
    {
        if (cases.Length == 0 || cases.Any(c => c.Name.Length == 0) || cases.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != cases.Length ||
            !indexed && field.Kind is not (ScriptSettingKind.Text or ScriptSettingKind.Boolean)) return null;
        string Value(Case c) => indexed ? Index(c.Index) : field.Kind == ScriptSettingKind.Boolean ? SwitchValue(c.Name) ?? "" : c.Name;
        var choices = cases.Select(c => new ScriptSettingChoice(Value(c), c.Label)).Where(c => c.Value.Length > 0).ToArray();
        if (!choices.Any(c => c.Value == field.Value)) return null; // Unknown persisted value never maps to the first case.
        var on = kind == "switch" && cases.Length == 2 ? cases.FirstOrDefault(c => SwitchValue(c.Name) == "true") : null;
        var off = kind == "switch" && cases.Length == 2 ? cases.FirstOrDefault(c => SwitchValue(c.Name) == "false") : null;
        var rendered = field with { Group = group, Label = title, Description = help, Choices = choices,
            TrueValue = on is not null && off is not null ? Value(on) : null,
            FalseValue = on is not null && off is not null ? Value(off) : null, Requires = requirements };
        _result.Add(rendered);
        return rendered;
    }

    private ScriptSettingField? Multi(ScriptSettingField? field, JsonElement definition, Case[] cases, string group,
        string title, string help, IReadOnlyList<ScriptSettingCondition> requires)
    {
        if (field is not { Kind: ScriptSettingKind.MultiChoice } || cases.Length == 0 || cases.Any(c => c.Name.Length == 0) ||
            cases.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != cases.Length) return null;
        var selected = JsonSerializer.Deserialize<string[]>(field.Value) ?? [];
        if (selected.Any(s => !cases.Any(c => c.Name == s))) return null;
        var min = Math.Max(0, Integer(Pick(definition, "min_count"), 0));
        var max = Integer(Pick(definition, "max_count"), cases.Length);
        var rendered = field with { Group = group, Label = title, Description = help, Requires = requires,
            Choices = cases.Select(c => new ScriptSettingChoice(c.Name, c.Label)).ToArray(),
            Verify = value => (JsonSerializer.Deserialize<string[]>(value)?.Length ?? -1) is var count && count >= min && count <= max };
        _result.Add(rendered);
        return rendered;
    }

    private static string? SwitchValue(string raw) => raw.ToLowerInvariant() switch { "yes" or "y" => "true", "no" or "n" => "false", _ => null };

    private sealed record Case(string Name, string Label, int Index, bool HasChildren);
    private Case[] Cases(JsonElement definition)
    {
        var list = Pick(definition, "cases");
        if (_schema is null || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 180) return [];
        return list.EnumerateArray().Select((c, i) =>
        {
            var name = String(Pick(c, "name"));
            return new Case(name, _schema.Label(Pick(c, "label"), name), i, Strings(Pick(c, "option")).Any());
        }).ToArray();
    }

    private static Case? DefaultCase(Case[] cases, JsonElement definition) =>
        cases.FirstOrDefault(c => c.Name == String(Pick(definition, "default_case"))) ?? cases.FirstOrDefault();

    private string TaskTitle(string name, string ordinal) => (_schema?.TaskLabels.GetValueOrDefault(name) ?? SafeLabel(name))
        + (int.TryParse(ordinal, out var i) ? $" · {i + 1}" : "");

    private static string SafeLabel(string value) => string.Concat(value.Take(160).Where(c => !char.IsControl(c))).Trim();

    private static string Kind(JsonElement definition) =>
        String(Pick(definition, "type")) is { Length: > 0 } type ? type : "select";

    private void AddToggle(string[] path, string group, string label)
    {
        if (Find(path) is { Kind: ScriptSettingKind.Boolean } field)
            _result.Add(field with { Group = group, Label = label });
    }

    private ScriptSettingField? Find(string[] path) => _lookup.GetValueOrDefault(ScriptSettingDocument.Pointer(path));

    private ScriptSettingField? Insert(string[] parent, string key, ScriptSettingKind kind, string value, string? inner = null)
    {
        if (!_document.JsonObjects.TryGetValue(ScriptSettingDocument.Pointer(parent), out var location)) return null;
        string[] path = inner is null ? [.. parent, key] : [.. parent, inner, key];
        return ScriptSettingDocument.Field(path, kind, ScriptSettingStorage.Json, value, location.Offset, 0) with
        { Insertion = new(location.Offset, location.HasProperties, key, inner) };
    }

    private static string Index(int index) => index.ToString(CultureInfo.InvariantCulture);
}
