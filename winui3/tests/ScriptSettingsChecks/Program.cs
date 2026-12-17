using System.Text;
using System.Text.Json;
using Yomori.Services;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
static void Throws<T>(Action test, string message) where T : Exception
{
    try { test(); }
    catch (T) { return; }
    throw new Exception(message);
}

var knownProjects = new[] { "maaend", "m7a", "maa-bbb", "ok-ap", "maaend-alt" };
var configuredProjects = ScriptSettingsTaskProjects.Collect(knownProjects, new (bool, string?, string?)[]
{
    (true, " MaaEnd ", "m7a:daily"), // An explicit project takes precedence over an old preset.
    (true, "maaend", null), // A second task for the same project.
    (true, null, "M7A:daily"), // Legacy task with a valid project key.
    (true, null, "maaend-other:daily"), // A prefix alone is not a match.
    (true, null, "maaend-alt:"), // The legacy identifier must include a preset.
    (true, "unknown", "ok-ap:daily"), // Do not guess when explicitly bound to another project.
    (true, null, null), // A manually added task cannot identify a catalog project.
    (false, "maa-bbb", null),
});
Check(configuredProjects.SetEquals(["maaend", "m7a"]), "Only catalog projects used by script tasks should be listed once.");
Check(ScriptSettingsTaskProjects.Collect(knownProjects, Array.Empty<(bool, string?, string?)>()).Count == 0,
    "Unconfigured script projects should not be shown when the task list is empty.");
Check(ScriptSettingsTaskProjects.Matches("m7a", null, "M7A:daily") &&
      !ScriptSettingsTaskProjects.Matches("m7a", "maaend", "m7a:daily"),
    "Installation scanning and visibility must resolve the same task project.");

const string json = """
    {
      // the script keeps this comment
      "Options": { "Runs": 2, "Enabled": true, "Name": "原值", },
      "Credentials": { "Account": "private account", "Value": "private credential" },
      "Runtime": { "command": "do not edit", "nullSetting": null }
    }
    """;
var plain = Encoding.UTF8.GetBytes(json);
var bom = new byte[] { 0xef, 0xbb, 0xbf };
var input = bom.Concat(plain).ToArray();
var generic = ScriptSettingDocument.Parse(input, ".jsonc");
Check(generic.Fields.Count == 3, "Only three ordinary values should be editable.");
Check(generic.Fields.All(f => !f.Value.Contains("private", StringComparison.Ordinal)), "Hidden credentials must not enter the editor.");
var edits = new Dictionary<string, string> { ["/Options/Runs"] = "7", ["/Options/Enabled"] = "false", ["/Options/Name"] = "新值" };
var changed = generic.Apply(generic.Fields, edits);
Check(changed.AsSpan().StartsWith(bom), "UTF-8 BOM must be preserved.");
Check(Encoding.UTF8.GetString(changed.AsSpan(3)) == json.Replace("\"Runs\": 2", "\"Runs\": 7")
    .Replace("\"Enabled\": true", "\"Enabled\": false").Replace("原值", "新值"), "Changed surrounding bytes in JSONC.");
Throws<InvalidDataException>(() => generic.Apply(generic.Fields, new Dictionary<string, string> { ["/Options/Runs"] = "7.1" }),
    "Invalid numeric type accepted.");
Throws<InvalidDataException>(() => ScriptSettingDocument.Parse(Encoding.UTF8.GetBytes("{\"a\":1,\"a\":2}"), ".json"),
    "Duplicate properties must not be writable.");
Throws<InvalidDataException>(() => ScriptSettingDocument.Parse(new byte[ScriptSettingDocument.MaxBytes + 1], ".json"),
    "Oversized file must be rejected.");

var yaml = "global:\r\n  enabled: true # note\r\n  count: 2\r\n  label: early\r\n  date: 2026-10-28\r\n" +
    "  token: do_not_expose\r\n  script_log: |\r\n    spoofed_key: true\r\n  thread: 3\r\n";
var utf16 = new UnicodeEncoding(false, true, true);
var yamlDoc = ScriptSettingDocument.Parse(utf16.GetPreamble().Concat(utf16.GetBytes(yaml)).ToArray(), ".yaml");
Check(yamlDoc.Fields.Count == 4 && yamlDoc.Fields.All(f => !f.Id.Contains("spoofed", StringComparison.Ordinal)),
    "Only known line-oriented YAML scalars should be editable.");
var patchedYaml = yamlDoc.Apply(yamlDoc.Fields, new Dictionary<string, string> { ["/global/label"] = "明早", ["/global/count"] = "9" });
Check(patchedYaml.AsSpan().StartsWith(utf16.GetPreamble()), "UTF-16 BOM must be preserved.");
Check(utf16.GetString(patchedYaml.AsSpan(2)) == yaml.Replace("count: 2", "count: 9").Replace("label: early", "label: \"明早\""),
    "YAML comments, layout and encoding must survive.");

var listYaml = "tasks:\n- name: one\n  enabled: true\n- name: two\n  enabled: false\n";
var listDoc = ScriptSettingDocument.Parse(Encoding.UTF8.GetBytes(listYaml), ".yml");
Check(listDoc.Fields.Count == 4 && listDoc.Fields.Count(f => f.Kind == ScriptSettingKind.Boolean) == 2,
    "Indentless ordinary YAML sequence items must have distinct fields.");
var listChanged = listDoc.Apply(listDoc.Fields, new Dictionary<string, string> { ["/tasks/[2]/enabled"] = "true" });
Check(Encoding.UTF8.GetString(listChanged) == listYaml.Replace("enabled: false", "enabled: true"),
    "YAML list edits must not modify a sibling item.");

const string rootPi = """
    {
      "version": "1.0-test",
      "languages": { "zh_cn": "./lang.json" },
      "import": ["./tasks/options.json"],
      "task": [{ "name": "Run", "label": "$run" }]
    }
    """;
const string optionPi = """
    {
      "option": {
        "mode": { "type": "select", "default_case": "light",
          "cases": [{"name":"light","label":"轻量"},{"name":"full","label":"完整"}] },
        "flag": { "type": "switch", "default_case": "No",
          "cases": [{"name":"No","option":["count"]},{"name":"Yes","option":["count"]}] },
        "count": { "type": "input", "inputs": [
          {"name":"times","default":"3","pipeline_type":"int","verify":"^[1-9][0-9]?$"},
          {"name":"comment","default":""}, {"name":"login","password":true} ] },
        "choices": { "type": "checkbox", "min_count": 1, "max_count": 2, "default_case":["a"],
          "cases":[{"name":"a"},{"name":"b"}] }
      }
    }
    """;
const string mfaa = """
    {
      "InstanceName": "one",
      "OptionStorageVersion": 2,
      "TaskItems": [{
        "name": "Run",
        "default_check": true,
        "option": [
          { "name": "mode", "index": 0, "selected_case": "light", "unknown": 111 },
          { "name": "flag", "sub_options": [{ "name": "count", "data":{"login":"masked"} }] },
          { "name": "choices" },
          { "name": "count" }
        ]
      }]
    }
    """;
const string mxu = """
    {
      "lastActiveInstanceId":"one",
      "instances":[{"id":"one","name":"实例","controllerName":"Win32","tasks":[{
        "taskName":"Run","enabled":false,"enabledByController":{"Win32":true},"optionValues":{
          "mode":{"type":"select","caseName":"light"},
          "choices":{"type":"checkbox","caseNames":[]},
          "count":{"type":"input","values":{"times":"3","login":"masked"}}
        }
      }]}]
    }
    """;
const string mfw = """
    {
      "name":"Run",
      "item_id":"test",
      "tasks":[{"name":"Run","item_id":"normal","is_checked":true,"task_option":{
        "mode":{"value":"light"},"count":{"value":{"times":"5","login":"masked"}},
        "flag":{"value":"No","branches":{"No":{"count":{"times":"3"}}}}
      }}]
    }
    """;

var folder = Path.Combine(Path.GetTempPath(), $"Yomori-script-settings-check-{Guid.NewGuid():N}");
Directory.CreateDirectory(folder);
try
{
    Directory.CreateDirectory(Path.Combine(folder, "tasks"));
    Directory.CreateDirectory(Path.Combine(folder, "config", "instances"));
    File.WriteAllText(Path.Combine(folder, "interface.json"), rootPi);
    File.WriteAllText(Path.Combine(folder, "lang.json"), """{"run":"作战"}""");
    File.WriteAllText(Path.Combine(folder, "tasks", "options.json"), optionPi);
    var schema = ScriptProjectInterface.Load(folder)!;
    Check(schema.Options.Count == 4 && schema.Definitions.Count >= 2, "Imported PI definitions not loaded.");
    Check(schema.Options["mode"].GetProperty("cases")[1].GetProperty("name").GetString() == "full", "PI case order changed.");

    var executableFixture = Path.Combine(folder, "config", "instances", "first.json");
    File.WriteAllText(executableFixture, mfaa);
    var relative = Path.GetRelativePath(folder, executableFixture);
    using var mfaaRoot = JsonDocument.Parse(mfaa);
    var native = ScriptSettingDocument.Parse(ScriptSettingFiles.Read(folder, relative), ".json");
    var (front, fields) = new ScriptMaaSettings(native, schema).Project(mfaaRoot.RootElement, "mfaa")!.Value;
    Check(front == "MFAAvalonia", "Wrong MFAA format.");
    Check(fields.All(f => !f.Id.EndsWith("/login", StringComparison.Ordinal)), "PI password field leaked.");
    var mode = fields.Single(f => f.Id.EndsWith("/selected_case", StringComparison.Ordinal) && f.Path.Contains("0") && f.Mirrors is not null);
    var toggle = fields.Single(f => f.Insertion is { Key: "selected_case" });
    Check(toggle.TrueValue == "Yes" && toggle.FalseValue == "No", "Switch order must be based on PI case names.");
    var conditional = fields.Single(f => f.Requires is { Count: 1 } && f.Id.EndsWith("/times", StringComparison.Ordinal));
    Check(conditional.Requires![0].Values.SequenceEqual(new[] { "No" }), "Only the existing active branch should be shown.");
    var firstSnapshot = new ScriptSettingSnapshot(folder, relative, native, fields, front, schema.Definitions, folder);
    var multi = fields.Single(f => f.Kind == ScriptSettingKind.MultiChoice);
    var generatedInputs = fields.Where(f => f.Insertion is { Parent: "data" }).ToArray();
    Check(generatedInputs.Length == 2, "New PI input overrides must be created without password fields.");
    Throws<InvalidDataException>(() => native.Apply(fields, new Dictionary<string, string> { [generatedInputs[0].Id] = "-5" }),
        "PI input regex was not enforced.");
    Throws<InvalidDataException>(() => native.Apply(fields, new Dictionary<string, string> { [multi.Id] = "[]" }),
        "PI checkbox range was not enforced.");
    var overrideEdits = new Dictionary<string, string>
    {
        [mode.Id] = "full", [toggle.Id] = "Yes", [multi.Id] = "[\"b\"]",
        [generatedInputs[0].Id] = "9", [generatedInputs[1].Id] = "note",
    };
    ScriptSettingFiles.Save(firstSnapshot, overrideEdits);
    using var applied = JsonDocument.Parse(File.ReadAllBytes(executableFixture));
    var options = applied.RootElement.GetProperty("TaskItems")[0].GetProperty("option");
    Check(options[0].GetProperty("selected_case").GetString() == "full" && options[0].GetProperty("index").GetInt32() == 1 &&
        options[0].GetProperty("unknown").GetInt32() == 111, "Stable case/save mirror or unrelated data changed.");
    Check(options[1].GetProperty("selected_case").GetString() == "Yes" &&
        options[1].GetProperty("sub_options")[0].GetProperty("data").GetProperty("login").GetString() == "masked",
        "Existing native branch data not preserved.");
    Check(options[2].GetProperty("selected_cases")[0].GetString() == "b" &&
        options[3].GetProperty("data").GetProperty("times").GetString() == "9" &&
        options[3].GetProperty("data").GetProperty("comment").GetString() == "note", "Created overrides were not written.");
    Check(ScriptSettingFiles.HasBackup(folder, relative) && File.ReadAllText(executableFixture + ScriptSettingFiles.BackupSuffix) == mfaa,
        "Original file not preserved in save backup.");
    Throws<InvalidOperationException>(() => ScriptSettingFiles.Save(firstSnapshot, overrideEdits), "Stale editor overwrote newer config.");
    var latest = ScriptSettingDocument.Parse(File.ReadAllBytes(executableFixture), ".json");
    ScriptSettingFiles.Save(new(folder, relative, latest, latest.Fields, front), new Dictionary<string, string>(), restore: true);
    Check(File.ReadAllText(executableFixture) == mfaa, "Restore did not recover the previous bytes.");
    File.AppendAllText(Path.Combine(folder, "interface.json"), "\n");
    Throws<InvalidOperationException>(() => ScriptSettingFiles.Save(firstSnapshot, overrideEdits),
        "A changed script definition should invalidate stale enum mappings.");
    Check(ScriptSettingFiles.Existing(folder, "config/../interface.json") is null &&
        ScriptSettingFiles.Existing(folder, @"config\instances\first.json:stream") is null &&
        !ScriptSettingFiles.EditablePath("resources/pipeline/config.json") &&
        !ScriptSettingFiles.EditablePath("interface.json") && !ScriptSettingFiles.EditablePath("Task.exe"),
        "Unsafe resource/path accepted.");

    using var mxuRoot = JsonDocument.Parse(mxu);
    var mxuDoc = ScriptSettingDocument.Parse(Encoding.UTF8.GetBytes(mxu), ".json");
    var (mxuName, mxuFields) = new ScriptMaaSettings(mxuDoc, schema).Project(mxuRoot.RootElement, "mxu")!.Value;
    var enable = mxuFields.Single(f => f.Kind == ScriptSettingKind.Boolean);
    var mxuCase = mxuFields.Single(f => f.Id.EndsWith("/caseName", StringComparison.Ordinal));
    Check(mxuName == "MXU" && enable.Id.EndsWith("/enabledByController/Win32", StringComparison.Ordinal) && enable.Value == "true",
        "Edit target must be the current MXU controller.");
    using var mxuAfter = JsonDocument.Parse(mxuDoc.Apply(mxuFields, new Dictionary<string, string> { [enable.Id] = "false", [mxuCase.Id] = "full" }));
    var mxuTask = mxuAfter.RootElement.GetProperty("instances")[0].GetProperty("tasks")[0];
    Check(mxuTask.GetProperty("enabledByController").GetProperty("Win32").ValueKind == JsonValueKind.False &&
        mxuTask.GetProperty("optionValues").GetProperty("mode").GetProperty("caseName").GetString() == "full",
        "MXU edits did not round-trip.");

    using var mfwRoot = JsonDocument.Parse(mfw);
    var mfwDoc = ScriptSettingDocument.Parse(Encoding.UTF8.GetBytes(mfw), ".json");
    var (mfwName, mfwFields) = new ScriptMaaSettings(mfwDoc, schema).Project(mfwRoot.RootElement, "mfw")!.Value;
    // The PI defines both a stored input and an absent, editable default. Neither
    // unresolved branch controls nor password inputs belong in the result.
    string[] expectedMfwFields =
    [
        "/tasks/0/is_checked",
        "/tasks/0/task_option/count/value/comment",
        "/tasks/0/task_option/count/value/times",
        "/tasks/0/task_option/mode/value",
    ];
    Check(mfwName == "MFW-PyQt6" && mfwFields.Select(f => f.Id).Order(StringComparer.Ordinal)
        .SequenceEqual(expectedMfwFields), "Unexpected MFW settings paths: " + string.Join(", ", mfwFields.Select(f => f.Id)));
    var comment = mfwFields.Single(f => f.Id.EndsWith("/comment", StringComparison.Ordinal));
    Check(comment.Insertion is not null && comment.Value == "", "Optional MFW input default is not safe to insert.");
    using var mfwAfter = JsonDocument.Parse(mfwDoc.Apply(mfwFields, new Dictionary<string, string> { [comment.Id] = "note" }));
    var savedMfwInputs = mfwAfter.RootElement.GetProperty("tasks")[0].GetProperty("task_option").GetProperty("count").GetProperty("value");
    Check(savedMfwInputs.GetProperty("comment").GetString() == "note" &&
        savedMfwInputs.GetProperty("login").GetString() == "masked", "MFW input insertion changed an unrelated private value.");
    RepresentativeChecks.Run(folder);
}
finally
{
    Directory.Delete(folder, recursive: true);
}
Console.WriteLine("Script settings: portable codecs, PI imports, MFAAvalonia/MXU/MFW storage, type checks, conflict, bounds and backup/restore passed.");
