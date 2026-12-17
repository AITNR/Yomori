using System.Text;
using System.Text.Json;
using Yomori.Services;

internal static class RepresentativeChecks
{
    internal static void Run(string temp)
    {
        MaaEnd(Path.Combine(temp, "maaend"));
        March7(Path.Combine(temp, "m7a"));
        MaaBbb(Path.Combine(temp, "maabbb"));
        OkAp(Path.Combine(temp, "okap"));
        Console.WriteLine("Representative settings: MaaEnd MXU, March 7th, Maa_bbb MFW-PyQt6 and ok-ap passed.");
    }

    private static void MaaEnd(string root)
    {
        const string native = """
            {
              "version":"1.0.0","lastActiveInstanceId":"profile-a","settings":{"theme":"system","allowLanAccess":false},
              "instances":[
                {"id":"profile-a","name":"主号","controllerName":"Win32-Front","resourceName":"官服","tasks":[
                  {"id":"local-task","taskName":"领取奖励","enabled":true,"enabledByController":{"Win32-Front":true,"Adb":false},
                   "optionValues":{"作战模式":{"type":"select","caseName":"普通"}}}]},
                {"id":"profile-b","name":"测试","controllerName":"Adb","resourceName":"官服","tasks":[]}
              ],
              "globalOptionValues":{}
            }
            """;
        const string pi = """
            {"name":"MaaEnd","interface_version":2,
             "import":["tasks/reward.json","tasks/delivery-large.json"],
             "global_option":["显示结果"],
             "option":{"显示结果":{"type":"checkbox","min_count":1,"default_case":["简介"],
               "cases":[{"name":"简介"},{"name":"详细"}]}}}
            """;
        const string task = """
            {"task":[{"name":"领取奖励","option":["作战模式","测试开关"]}],"option":{
              "作战模式":{"type":"select","cases":[{"name":"普通"},{"name":"强化","option":["次数"]}]},
              "测试开关":{"type":"switch","default_case":"No","cases":[{"name":"No"},{"name":"Yes"}]},
              "次数":{"type":"input","inputs":[{"name":"执行次数","default":"3","verify":"^[0-9]+$","pipeline_type":"int"},
                {"name":"备注","default":""},{"name":"登录","password":true}]}
            }}
            """;
        Write(root, "interface.json", pi);
        Write(root, "tasks/reward.json", task);
        var largeOverride = new string('x', 2351091);
        Write(root, "tasks/delivery-large.json", JsonSerializer.Serialize(new
        {
            option = new { LargeDelivery = new { type = "select", cases = new[] {
                new { name = "A", pipeline_override = new { blob = largeOverride } },
            } } },
        }));
        ExpectRejection(() => ScriptProjectInterface.Load(root));
        var compact = ScriptProjectInterface.Load(root, allowMaaEndDefinition: true)!;
        Need(!compact.Options["LargeDelivery"].GetProperty("cases")[0].TryGetProperty("pipeline_override", out _) &&
            compact.Definitions.Any(f => f.ByteLength > ScriptSettingDocument.MaxBytes),
            "MaaEnd large PI should load within the specific budget, but pipeline payload must not survive projection.");
        Write(root, "config/mxu.json", native);
        Write(root, "config/mxu-MaaEnd.json", native);
        var loc = ScriptRepresentativeLocations.Discover("maaend", root, CancellationToken.None).Single();
        Need(loc.Preferred && loc.RelativePath == "config/mxu-MaaEnd.json", "MXU selected a stale generic config.");

        var (doc, names, fields) = ProjectMaa(root, native, "mxu", true, false);
        Need(names == "MXU" && fields.Any(f => f.Group.Contains("主号（当前实例）", StringComparison.Ordinal)), "MaaEnd active instance not identified.");
        Need(fields.All(f => !f.Id.Contains("allowLanAccess", StringComparison.Ordinal) && !f.Id.Contains("登录", StringComparison.Ordinal)),
            "Network or password configuration is not editable here.");
        var settings = fields.Single(f => f.Id == "/settings/autoStartInstanceId");
        var autorun = fields.Single(f => f.Id == "/settings/autoRunOnLaunch");
        Need(settings.Choices!.Any(c => c.Label == "主号（当前实例）" && c.Value == "profile-a") &&
            autorun.Requires!.Single().Values.Contains("profile-b"), "MaaEnd UI must store IDs, not display names.");
        var enable = fields.Single(f => f.Id.EndsWith("enabledByController/Win32-Front", StringComparison.Ordinal));
        var chosen = fields.Single(f => f.Id.EndsWith("作战模式/caseName", StringComparison.Ordinal));
        var nested = fields.Single(f => f.Id.EndsWith("次数/values/执行次数", StringComparison.Ordinal));
        Need(nested.Requires!.Single().Values.SequenceEqual(new[] { "强化" }), "MXU default field must retain PI branch activation.");
        using var result = JsonDocument.Parse(doc.Apply(fields, new Dictionary<string, string>
        {
            [settings.Id] = "profile-b", [autorun.Id] = "true", [enable.Id] = "false", [chosen.Id] = "强化",
            [nested.Id] = "7", [fields.Single(f => f.Id.EndsWith("次数/values/备注", StringComparison.Ordinal)).Id] = "验证",
            [fields.Single(f => f.Id.EndsWith("测试开关/value", StringComparison.Ordinal)).Id] = "true",
            [fields.Single(f => f.Id == "/globalOptionValues/显示结果/caseNames").Id] = "[\"详细\"]",
        }));
        var cfg = result.RootElement;
        Need(cfg.GetProperty("settings").GetProperty("autoStartInstanceId").GetString() == "profile-b" &&
            cfg.GetProperty("settings").GetProperty("autoRunOnLaunch").GetBoolean(), "Startup settings were not persisted.");
        var tasks = cfg.GetProperty("instances")[0].GetProperty("tasks")[0];
        Need(!tasks.GetProperty("enabled").GetBoolean() && !tasks.GetProperty("enabledByController").GetProperty("Win32-Front").GetBoolean() &&
            !tasks.GetProperty("enabledByController").GetProperty("Adb").GetBoolean(), "Overrides must affect only the current controller.");
        var values = tasks.GetProperty("optionValues");
        Need(values.GetProperty("作战模式").GetProperty("caseName").GetString() == "强化" &&
            values.GetProperty("次数").GetProperty("type").GetString() == "input" &&
            values.GetProperty("次数").GetProperty("values").GetProperty("执行次数").GetString() == "7" &&
            values.GetProperty("次数").GetProperty("values").GetProperty("备注").GetString() == "验证" &&
            values.GetProperty("测试开关").GetProperty("value").GetBoolean() &&
            cfg.GetProperty("globalOptionValues").GetProperty("显示结果").GetProperty("caseNames")[0].GetString() == "详细",
            "MaaEnd typed options did not round-trip through native storage.");
    }

    private static void March7(string root)
    {
        const string shared = """
            # Sample values normalized from the desktop schema; not a real user's config.
            reward_enable: True
            reward_mail_enable: false # only this value should change
            local_control_mode: foreground
            use_background_screenshot: true
            echo_of_war_enable: True
            echo_of_war_start_day_of_week: 1
            last_run_timestamp: 1740000000
            login_token: synthetic-secret
            """;
        Write(root, "config.yaml", shared);
        Write(root, "userdata/config.yaml", shared);
        Write(root, "userdata/migration.json", """{"phase":"moving"}""");
        Write(root, "settings/accounts/1001/plan.yaml", shared);
        Write(root, "settings/accounts/1001/state.yaml", """last_run_timestamp: 0""");
        Write(root, "userdata/accounts/2001/plan.yaml", shared);
        Write(root, "userdata/accounts/2001/state.yaml", """last_run_timestamp: 0""");
        var duringMigration = ScriptRepresentativeLocations.Discover("m7a", root, CancellationToken.None);
        Need(duringMigration.First().RelativePath == "config.yaml" &&
            duringMigration.All(x => !x.RelativePath.StartsWith("userdata", StringComparison.Ordinal)), "In-progress migration selected the wrong March 7th source.");
        File.Delete(Path.Combine(root, "userdata", "migration.json"));
        var modern = ScriptRepresentativeLocations.Discover("m7a", root, CancellationToken.None);
        Need(modern.First().RelativePath == "userdata/config.yaml" && modern.Count == 2 &&
            modern[1].RelativePath.EndsWith("/plan.yaml", StringComparison.Ordinal), "Current layout should list only shared and independent plans.");

        var doc = ScriptSettingDocument.Parse(Encoding.UTF8.GetBytes(shared), ".yaml");
        var global = ScriptRepresentativeFields.Project("m7a", "userdata/config.yaml", doc.Fields);
        var independent = ScriptRepresentativeFields.Project("m7a", "userdata/accounts/2001/plan.yaml", doc.Fields);
        Need(global.Any(f => f.Id == "/reward_enable" && f.Kind == ScriptSettingKind.Boolean && f.Value == "true") &&
            global.Single(f => f.Id == "/local_control_mode").Choices!.Any(c => c.Value == "background") &&
            independent.All(f => f.Id is not ("/local_control_mode" or "/last_run_timestamp" or "/login_token")),
            "Typed YAML projection did not distinguish global options, plans, state and secrets.");
        Need(global.Single(f => f.Id == "/reward_mail_enable").Requires!.Single().FieldId == "/reward_enable",
            "The reward group must respect the native master switch.");
        var edited = doc.Apply(global, new Dictionary<string, string> { ["/reward_mail_enable"] = "true" });
        Need(Encoding.UTF8.GetString(edited) == shared.Replace("reward_mail_enable: false", "reward_mail_enable: true", StringComparison.Ordinal),
            "Should preserve case, comment, account state and secrets in the real YAML.");
        ExpectRejection(() => doc.Apply(global, new Dictionary<string, string> { ["/echo_of_war_start_day_of_week"] = "8" }));
    }

    private static void MaaBbb(string root)
    {
        const string native = """
            {"name":"日常实例","item_id":"bbb-main","tasks":[
              {"name":"领取材料","item_id":"task-01","is_checked":true,"task_option":{
                 "模式":{"value":"No","branches":{
                    "No":{"组内参数":{"挑战次数":"3"}},
                    "Yes":{"组内参数":{"value":{"挑战次数":"5"},"hidden":true}}
                 }}
              }}
            ]}
            """;
        const string pi = """
            {"name":"Maa_bbb","task":[{"name":"领取材料","option":["模式"]}],"option":{
                "模式":{"type":"switch","cases":[{"name":"No","option":["组内参数"]},{"name":"Yes","option":["组内参数"]}]},
                "组内参数":{"type":"input","inputs":[{"name":"挑战次数","pipeline_type":"int","verify":"^[0-9]+$"}]}
            }}
            """;
        Write(root, "interface.json", pi);
        Write(root, "config/multi_config.json", """{"config_list":["bbb-old","bbb-main"],"curr_config_id":"bbb-main"}""");
        Write(root, "config/configs/bbb-old.json", native);
        Write(root, "config/configs/bbb-main.json", native);
        var found = ScriptRepresentativeLocations.Discover("maabbb", root, CancellationToken.None);
        Need(found.Count == 2 && found[0].Preferred && found[0].RelativePath.EndsWith("/bbb-main.json", StringComparison.Ordinal),
            "Maa_bbb ignored the real active instance ID.");
        var (doc, _, fields) = ProjectMaa(root, native, "mfw", false, true);
        var toggle = fields.Single(f => f.Id.EndsWith("/模式/value", StringComparison.Ordinal));
        var nextField = fields.Single(f => f.Id.Contains("/Yes/", StringComparison.Ordinal));
        Need(toggle.TrueValue == "Yes" && toggle.WriteEffects is not null &&
            nextField.Requires!.Single().Values.SequenceEqual(new[] { "Yes" }), "MFW grouped branch toggle is not safe.");
        using var patched = JsonDocument.Parse(doc.Apply(fields, new Dictionary<string, string>
            { [toggle.Id] = "Yes", [nextField.Id] = "7" }));
        var saved = patched.RootElement.GetProperty("tasks")[0].GetProperty("task_option").GetProperty("模式");
        var no = saved.GetProperty("branches").GetProperty("No").GetProperty("组内参数");
        var yes = saved.GetProperty("branches").GetProperty("Yes").GetProperty("组内参数");
        Need(saved.GetProperty("value").GetString() == "Yes" && no.GetProperty("hidden").GetBoolean() &&
            no.GetProperty("value").GetProperty("挑战次数").GetString() == "3" && !yes.GetProperty("hidden").GetBoolean() &&
            yes.GetProperty("value").GetProperty("挑战次数").GetString() == "7",
            "MFW branch write did not preserve both branch values or update active flags.");

        const string legacy = """
            {"name":"日常实例","item_id":"bbb-main","tasks":[
              {"name":"领取材料","item_id":"task-01","is_checked":true,"task_option":{
                 "模式":{"value":"No","children":{
                   "模式_child_No_组内参数_0":{"value":{"挑战次数":"3"}},
                   "模式_child_Yes_组内参数_0":{"value":{"挑战次数":"5"},"hidden":true}}}
              }}
            ]}
            """;
        var (_, _, oldFields) = ProjectMaa(root, legacy, "mfw", false, true);
        Need(oldFields.Any(f => f.Id.Contains("child_No", StringComparison.Ordinal)) &&
            oldFields.All(f => !f.Id.Contains("child_Yes", StringComparison.Ordinal) && !f.Id.EndsWith("/模式/value", StringComparison.Ordinal)),
            "Old flat MFW data should expose only the active branch when a safe transition cannot be established.");
    }

    private static void OkAp(string root)
    {
        const string combat = """
            {"_enabled":false,"红条灵敏度 (%)":100,"启用倒计时检测":true,"多账户模式":true,"loginToken":"opaque"}
            """;
        Write(root, "configs/AutoCombatTask.json", combat);
        Write(root, "data/apps/ok-ap/working/configs/AutoCombatTask.json", combat);
        Write(root, "data/apps/ok-ap/working/configs/AutoSprintTask.json", """{"快速奔跑角色数量":2,"Shift 连按间隔 (ms)":150}""");
        Write(root, "data/apps/ok-ap/working/configs/cloud/AutoCombatTask.json", combat);
        Write(root, "data/apps/ok-ap/working/configs/AccountLoginTask.json", """{"password":"never read for settings"}""");
        var available = ScriptRepresentativeLocations.Discover("okap", root, CancellationToken.None);
        Need(available.Count == 3 && available.All(f => f.RelativePath.Contains("working", StringComparison.Ordinal)) &&
            available.Count(f => f.Caption!.Contains("云游戏", StringComparison.Ordinal)) == 1, "ok-ap located the wrong working or cloud data directory.");
        var doc = ScriptSettingDocument.Parse(Encoding.UTF8.GetBytes(combat), ".json");
        var fields = ScriptRepresentativeFields.Project("okap", "AutoCombatTask.json", doc.Fields);
        Need(fields.Any(f => f.Id == "/_enabled" && f.Label == "启用触发任务") && fields.All(f =>
            f.Id != "/loginToken" && f.Id != "/多账户模式"), "Wrong ok-script trigger or account fields.");
        ExpectRejection(() => doc.Apply(fields, new Dictionary<string, string> { ["/红条灵敏度 (%)"] = "201" }));
        using var result = JsonDocument.Parse(doc.Apply(fields, new Dictionary<string, string>
            { ["/_enabled"] = "true", ["/红条灵敏度 (%)"] = "120" }));
        Need(result.RootElement.GetProperty("_enabled").GetBoolean() &&
            result.RootElement.GetProperty("红条灵敏度 (%)").GetInt32() == 120 &&
            result.RootElement.GetProperty("loginToken").GetString() == "opaque", "Wrong ok-ap persistence target.");
    }

    private static (ScriptSettingDocument Document, string Adapter, IReadOnlyList<ScriptSettingField> Fields) ProjectMaa(
        string root, string content, string kind, bool maaEnd, bool maaBbb)
    {
        var doc = ScriptSettingDocument.Parse(Encoding.UTF8.GetBytes(content), ".json", maaBbb);
        using var json = JsonDocument.Parse(content);
        var (adapter, fields) = new ScriptMaaSettings(doc, ScriptProjectInterface.Load(root, allowMaaEndDefinition: maaEnd), maaEnd, maaBbb).Project(json.RootElement, kind)!.Value;
        return (doc, adapter, fields);
    }

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void Need(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private static void ExpectRejection(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Expected the edited value to be rejected.");
    }
}
