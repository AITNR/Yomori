using System.Text.Json.Nodes;
using Yomori.Models;
using Yomori.Services;

var assertions = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    assertions++;
    Console.WriteLine($"PASS {name}");
}

static string Json(TaskConfig task) => task.ReadMasProfileJson() ?? "{}";

static JsonArray Arr(params string[] values)
{
    var array = new JsonArray();
    foreach (var value in values) array.Add(value);
    return array;
}

static JsonObject Wire(string wire, bool nullable = false) =>
    new() { ["wire"] = wire, ["nullable"] = nullable };

static JsonObject HostSchemaFrame()
{
    return new JsonObject
    {
        ["schema"] = new JsonObject
        {
            ["version"] = 1,
            ["module"] = "probe_adapter",
            ["script_type"] = "Probe",
            ["plugin_hash"] = new string('a', 64),
            ["capabilities"] = new JsonObject { ["used_slots"] = true },
            ["script_root"] = new JsonObject { ["group"] = "Info", ["field"] = "RootPath" },
            ["elevation_fields"] = new JsonArray(
                new JsonObject { ["group"] = "Run", ["field"] = "UseAdmin" }),
            ["identity_fields"] = new JsonArray(
                new JsonObject { ["group"] = "Info", ["field"] = "id" },
                new JsonObject { ["group"] = "Info", ["field"] = "name" }),
            ["projection"] = new JsonObject
            {
                ["script"] = new JsonObject
                {
                    ["Info"] = Arr("RootPath", "Name"),
                    ["Run"] = Arr("UseAdmin", "Limit")
                },
                ["user"] = new JsonObject
                {
                    ["Data"] = Arr("ProxyTimes", "LastProxyDate"),
                    ["Info"] = Arr("id", "name")
                }
            },
            ["writeback"] = new JsonObject
            {
                ["script"] = new JsonObject
                {
                    ["Run"] = new JsonObject { ["LastRun"] = Wire("string") }
                },
                ["user"] = new JsonObject
                {
                    ["Data"] = new JsonObject
                    {
                        ["ProxyTimes"] = Wire("int"),
                        ["LastProxyDate"] = Wire("string", nullable: true)
                    },
                    ["Info"] = new JsonObject
                    {
                        ["id"] = Wire("string"),
                        ["name"] = Wire("string"),
                        ["password"] = Wire("string"),
                        ["token"] = Wire("string"),
                        ["plan_mode"] = Wire("string")
                    }
                }
            }
        }
    };
}

var bettergi = MasProfile.CreateDefault("BetterGI", @"C:\Games\BetterGI", "测试托管");
Check(bettergi.Script["Info"]!["RootPath"]!.GetValue<string>() == @"C:\Games\BetterGI", "default BetterGI root path");
Check(bettergi.Script["Info"]!["Name"]!.GetValue<string>() == "测试托管", "default BetterGI name");
Check(bettergi.Script["Run"]!["UseAdmin"]!.GetValue<bool>() == false, "default BetterGI stays non-elevated");
bettergi.AccountName = "老玩家";
bettergi.AccountId = "13800000000";
bettergi.AccountPassword = "s3cret";
bettergi.AccountEnabled = false;
var summary = bettergi.Describe();
Check(!summary.Contains("s3cret") && !summary.Contains("13800000000"), "summary hides credentials");
var roundtrip = MasProfile.Parse(bettergi.ToJson(), "BetterGI");
Check(roundtrip.AccountName == "老玩家" && roundtrip.AccountId == "13800000000", "account fields roundtrip");
Check(roundtrip.AccountPassword == "s3cret" && !roundtrip.AccountEnabled, "credential and enabled roundtrip");
Check(JsonNode.Parse(roundtrip.ToJson()) is JsonObject root &&
      root["script"] is JsonObject && root["user"] is JsonObject && root["plans"] is JsonObject,
    "profile JSON has script, user and plans");

var legacy = MasProfile.Parse(
    "{\"script\":{},\"user\":{\"Info\":{\"Id\":\"old\",\"Password\":\"pw\",\"Name\":\"旧账号\",\"Status\":false}},\"plans\":{}}",
    "BetterGI");
Check(legacy.AccountId == "old" && legacy.AccountPassword == "pw" && legacy.AccountName == "旧账号", "legacy Info fields read");
Check(!legacy.AccountEnabled, "legacy Status read");
legacy.AccountId = "new";
legacy.AccountPassword = "np";
var migrated = JsonNode.Parse(legacy.ToJson())!.AsObject();
Check(migrated["user"]!["info"]!["id"]!.GetValue<string>() == "new", "writes modern info key");
Check(migrated["user"]!["Info"] is JsonObject oldInfo && !oldInfo.ContainsKey("Id") && !oldInfo.ContainsKey("Password"),
    "clears legacy credential aliases");

const string accountA = "a1111111-1111-1111-1111-111111111111";
const string accountB = "b2222222-2222-2222-2222-222222222222";
var manifestOkNteSchema = MasEditorSchema.Legacy("OkNte").WithScriptRoot("Info", "RootPath", "dir");
var normalizedOkNte = MasProfile.NormalizeSchema("OkNte", manifestOkNteSchema);
Check(normalizedOkNte.ScriptRootGroup == "Script" &&
      normalizedOkNte.ScriptRootField == "ScriptPath" &&
      normalizedOkNte.ScriptRootIsFile, "OkNte normalizes script root to file declaration");
var oknteRoot = Path.Combine(Path.GetTempPath(), "yomori-oknte-" + Guid.NewGuid().ToString("N"));
var oknteExe = Path.Combine(oknteRoot, "ok-nte.exe");
Check(MasProfile.ScriptValueFromScriptPath(oknteExe, normalizedOkNte) == Path.GetFullPath(oknteExe),
    "OkNte derives executable path from selected script");
var oknte = MasProfile.CreateDefault("OkNte", oknteExe, "异环", manifestOkNteSchema);
Check(oknte.Schema.ScriptRootGroup == "Script" && oknte.Schema.ScriptRootIsFile,
    "OkNte default profile uses normalized schema");
Check(oknte.Script["Script"]!["ScriptPath"]!.GetValue<string>() == oknteExe,
    "OkNte default script stores Script.ScriptPath");
Check(oknte.Script["Info"]!["RootPath"]!.GetValue<string>() == oknteRoot,
    "OkNte default script stores Info.RootPath directory");
oknte.Script["Script"]!["Custom"] = "keep";
oknte.Script["Script"]!["ScriptPath"] = "stale";
oknte.SetScriptRootPath(oknteExe);
Check(oknte.Script["Script"]!["ScriptPath"]!.GetValue<string>() == oknteExe &&
      oknte.Script["Info"]!["RootPath"]!.GetValue<string>() == oknteRoot &&
      oknte.Script["Script"]!["Custom"]!.GetValue<string>() == "keep",
    "OkNte root sync updates both paths and keeps unknown script fields");

var firstAccount = oknte.SelectedAccountId;
Check(Guid.TryParse(firstAccount, out _) && char.IsAsciiLetter(firstAccount[0]) &&
      firstAccount.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.'),
    "new account id is both UUID and MAS token");
oknte.AccountName = "甲";
oknte.AccountId = "acct-id-1";
oknte.AccountPassword = "pw-1";
var firstPlan = oknte.AddPlan("周计划");
var secondPlan = oknte.AddPlan("日活动");
oknte.AccountPlanId = firstPlan;
var secondAccount = oknte.AddAccount("乙");
Check(secondAccount != firstAccount && oknte.AccountCount == 2 && oknte.SelectedAccountId == secondAccount,
    "add account selects new account");
Check(Guid.TryParse(secondAccount, out _) && char.IsAsciiLetter(secondAccount[0]),
    "second account id is both UUID and MAS token");
oknte.AccountId = "acct-id-2";
oknte.AccountPassword = "pw-2";
oknte.AccountPlanId = secondPlan;
oknte.User["Custom"] = new JsonObject { ["Keep"] = "second-only" };
Check(oknte.SelectAccount(firstAccount) && oknte.AccountName == "甲" &&
      oknte.AccountId == "acct-id-1" && oknte.AccountPassword == "pw-1" &&
      oknte.AccountPlanId == firstPlan, "selecting account restores its fields and plan");
oknte.AccountName = "甲改";
Check(oknte.SelectAccount(secondAccount) && oknte.AccountName == "乙" &&
      oknte.AccountId == "acct-id-2" && oknte.AccountPlanId == secondPlan &&
      oknte.User["Custom"]!["Keep"]!.GetValue<string>() == "second-only",
    "account edits stay isolated and preserve unknown groups");

oknte.SelectAccount(firstAccount);
var multiRoot = JsonNode.Parse(oknte.ToJson())!.AsObject();
Check(multiRoot["users"] is JsonObject usersMap && usersMap.Count == 2 &&
      usersMap[firstAccount] is JsonObject && usersMap[secondAccount] is JsonObject,
    "multi-account JSON writes complete users map");
Check(multiRoot["user"] is JsonObject currentMirror &&
      JsonNode.DeepEquals(currentMirror, multiRoot["users"]![firstAccount]),
    "user field mirrors selected account for compatibility");
var reparsedMulti = MasProfile.Parse(oknte.ToJson(), "OkNte", manifestOkNteSchema);
Check(reparsedMulti.SelectedAccountId == firstAccount && reparsedMulti.AccountCount == 2,
    "parse restores selected account from user mirror");

Check(oknte.RemovePlan(firstPlan) && oknte.AccountPlanId == "Fixed",
    "removing plan resets selected account");
Check(oknte.SelectAccount(secondAccount) && oknte.AccountPlanId == secondPlan,
    "removing one plan leaves other references");
var remainingPlanJson = "{\"" + secondPlan +
    "\":{\"Info\":{\"Name\":\"保留计划\",\"Mode\":\"Weekly\",\"Note\":\"keep\"},\"ALL\":{\"Key\":{\"Configs\":{\"day\":1}}}}}";
oknte.SetPlansJson(remainingPlanJson);
var preservedPlan = JsonNode.Parse(oknte.GetPlanJson(secondPlan))!.AsObject();
Check(oknte.PlanName(secondPlan) == "保留计划" &&
      preservedPlan["Info"]!["Note"]!.GetValue<string>() == "keep" &&
      preservedPlan["ALL"]!["Key"]!["Configs"]!["day"]!.GetValue<int>() == 1,
    "plan JSON edit preserves unedited plan fields");
Check(oknte.AccountPlanId == secondPlan &&
      oknte.SelectAccount(firstAccount) && oknte.AccountPlanId == "Fixed",
    "plan edit keeps valid references and former removed references");
oknte.AccountPlanId = secondPlan;
oknte.SetPlansJson("{}");
Check(oknte.AccountPlanId == "Fixed" &&
      oknte.SelectAccount(secondAccount) && oknte.AccountPlanId == "Fixed",
    "replacing plans resets every missing reference");
oknte.SetPlansJson(remainingPlanJson);
oknte.SelectAccount(firstAccount);
oknte.AccountPlanId = secondPlan;
oknte.SelectAccount(secondAccount);
oknte.AccountPlanId = secondPlan;
Check(oknte.RemovePlan(secondPlan) && oknte.AccountPlanId == "Fixed" &&
      oknte.SelectAccount(firstAccount) && oknte.AccountPlanId == "Fixed",
    "removing a shared plan resets all accounts");

Check(oknte.RemoveAccount(firstAccount) && oknte.AccountCount == 1 &&
      oknte.SelectedAccountId == secondAccount, "removing selected account selects remaining");
try { oknte.RemoveAccount(secondAccount); Check(false, "last account cannot be removed"); }
catch (InvalidDataException) { Check(true, "last account cannot be removed"); }

var legacySingle = MasProfile.Parse(
    "{\"top\":{\"keep\":1},\"script\":{\"Custom\":{\"x\":2}}," +
    "\"user\":{\"info\":{\"name\":\"旧账号\"},\"Extra\":{\"keep\":3}},\"plans\":{}}",
    "OkNte", manifestOkNteSchema);
Check(legacySingle.AccountCount == 1 && legacySingle.AccountName == "旧账号",
    "legacy single account migrates into users");
var migratedLegacyRoot = JsonNode.Parse(legacySingle.ToJson())!.AsObject();
var migratedUsers = migratedLegacyRoot["users"] as JsonObject;
Check(migratedUsers is { Count: 1 }, "legacy single account saves as users map");
var migratedAccountId = legacySingle.SelectedAccountId;
Check(migratedUsers![migratedAccountId]!["Extra"]!["keep"]!.GetValue<int>() == 3 &&
      migratedLegacyRoot["top"]!["keep"]!.GetValue<int>() == 1 &&
      migratedLegacyRoot["script"]!["Custom"]!["x"]!.GetValue<int>() == 2,
    "legacy migration keeps unknown root, script and account fields");

var usersPriority = MasProfile.Parse(
    "{\"script\":{},\"users\":{\"" + accountA + "\":{\"info\":{\"name\":\"甲\"}}," +
    "\"" + accountB + "\":{\"info\":{\"name\":\"乙\"}}}," +
    "\"user\":{\"info\":{\"name\":\"乙\"}},\"plans\":{}}",
    "OkNte", manifestOkNteSchema);
Check(usersPriority.AccountCount == 2 && usersPriority.SelectedAccountId == accountB &&
      usersPriority.AccountName == "乙", "users take priority over legacy user mirror");

try { MasProfile.ValidateJson("{\"users\":[]}"); Check(false, "users section must be object"); }
catch (InvalidDataException) { Check(true, "users section must be object"); }
try { MasProfile.ValidateJson("{\"users\":{\"" + accountA + "\":[]}}"); Check(false, "users values must be objects"); }
catch (InvalidDataException) { Check(true, "users values must be objects"); }
try { MasProfile.ValidateJson("{\"users\":{\"1bad\":{}}}"); Check(false, "users ids must be valid tokens"); }
catch (InvalidDataException) { Check(true, "users ids must be valid tokens"); }

var okww = MasProfile.CreateDefault("Okww", @"D:\ok-ww", "鸣潮");
Check(!okww.UsesPassword && okww.UsesPlanMap, "Okww uses plans and no password field");
okww.AccountPassword = "ignored";
Check(okww.AccountPassword == string.Empty, "Okww ignores password input");
var plan = okww.AddPlan("日常");
okww.AccountPlanId = plan;
Check(okww.AccountPlanId == plan && okww.PlanIds.Count == 1, "Okww plan add and select");
var planNode = JsonNode.Parse(okww.GetPlanJson(plan))!;
Check(planNode["Info"]!["Name"]!.GetValue<string>() == "日常", "Okww plan uses Info.Name");
okww.SetPlanJson(plan, "{\"Info\":{\"Name\":\"周计划\",\"Mode\":\"Weekly\"}}");
Check(okww.PlanName(plan) == "周计划", "Okww plan rename");
Check(okww.RemovePlan(plan) && okww.AccountPlanId == "Fixed" && okww.PlanIds.Count == 0, "removing selected plan resets to Fixed");
okww.AccountPlanId = "Fixed";
Check(JsonNode.Parse(okww.ToJson())!["user"]!["info"]!["plan_mode"]!.GetValue<string>() == "Fixed", "Okww plan mode uses modern key");

var maa = MasProfile.CreateDefault("MAA", @"C:\MAA", "明日方舟");
Check(maa.UsesPassword && maa.UsesPlanMap && maa.FixedPlanValue == "-", "MAA uses password and '-' plan");
Check(maa.AccountPlanId == "-", "MAA default plan is '-'");
var maaPlan = maa.AddPlan();
Check(JsonNode.Parse(maa.GetPlanJson(maaPlan))!["info"]!["name"]!.GetValue<string>() == "计划 1", "MAA plan uses lowercase info");
maa.AccountPlanId = maaPlan;
Check(maa.AccountPlanId == maaPlan, "MAA plan selected");

bettergi.BetterGiPlanText = "{\"version\":1,\"steps\":[]}";
var oneDragon = JsonNode.Parse(bettergi.ToJson())!["user"]!["OneDragon"]!["Plan"]!.GetValue<string>();
Check(oneDragon.Contains("steps"), "BetterGI one-dragon plan stored as JSON string");
try { bettergi.BetterGiPlanText = "not-json"; Check(false, "invalid one-dragon plan rejected"); }
catch (InvalidDataException) { Check(true, "invalid one-dragon plan rejected"); }

try { bettergi.SetScriptJson("[]"); Check(false, "script JSON must be object"); }
catch (InvalidDataException) { Check(true, "script JSON must be object"); }
try { okww.SetPlansJson("{\"id\":1}"); Check(false, "plans values must be objects"); }
catch (InvalidDataException) { Check(true, "plans values must be objects"); }
bettergi.SetScriptRootPath(@"C:\NewBetterGI");
Check(JsonNode.Parse(bettergi.ToJson())!["script"]!["Info"]!["RootPath"]!.GetValue<string>() == @"C:\NewBetterGI", "BetterGI root path sync");
maa.SetScriptRootPath(@"C:\NewMAA");
Check(JsonNode.Parse(maa.ToJson())!["script"]!["info"]!["path"]!.GetValue<string>() == @"C:\NewMAA", "MAA root path sync");
try { MasProfile.ValidateJson("{\"user\":[]}"); Check(false, "profile section type validated"); }
catch (InvalidDataException) { Check(true, "profile section type validated"); }

var directory = Path.Combine(Path.GetTempPath(), "yomori-mas-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var executable = Path.Combine(directory, "BetterGI.exe");
    File.WriteAllText(executable, string.Empty);
    Check(MasProfile.ReadLegacyFile(executable) is null, "missing legacy config returns null");
    const string legacyJson = "{\"script\":{},\"user\":{\"info\":{\"id\":\"u\"}},\"plans\":{}}";
    File.WriteAllText(Path.Combine(directory, "yomori-mas.json"), legacyJson);
    Check(MasProfile.ReadLegacyFile(executable) == legacyJson, "legacy config file read");
    var task = new TaskConfig { MasPlugin = "auto-mas-bettergi-adapter", ScriptPath = executable };
    Check(task.ReadMasProfileJson() == legacyJson, "legacy fallback through TaskConfig");

    if (OperatingSystem.IsWindows())
    {
        const string plain = "{\"script\":{\"Info\":{\"RootPath\":\"C:\\\\G\"}},\"user\":{\"info\":{\"id\":\"u\",\"password\":\"p\"}},\"plans\":{}}";
        task.SetMasProfileJson(plain);
        Check(task.MasProfileJson is { Length: > 20 } && task.MasProfileJson != plain, "profile encrypted at rest");
        var raw = Convert.FromBase64String(task.MasProfileJson!);
        Check(!System.Text.Encoding.UTF8.GetString(raw).Contains("password"), "ciphertext is not plaintext");
        Check(task.ReadMasProfileJson() == plain, "TaskConfig decrypts profile");
        var clone = task.Clone();
        Check(clone.ReadMasProfileJson() == plain, "clone keeps encrypted profile");
        task.SetMasProfileJson(null);
        Check(task.MasProfileJson is null && task.ReadMasProfileJson() == legacyJson, "clearing profile falls back to legacy");
        task.MasProfileJson = "not-base64!!";
        try { task.ReadMasProfileJson(); Check(false, "corrupt ciphertext fails closed"); }
        catch (InvalidDataException) { Check(true, "corrupt ciphertext fails closed"); }
        task.MasProfileJson = null;
        task.SetMasProfileJson(plain);
        var tampered = Convert.FromBase64String(task.MasProfileJson!);
        tampered[^1] ^= 0x5a;
        task.MasProfileJson = Convert.ToBase64String(tampered);
        try { task.ReadMasProfileJson(); Check(false, "tampered ciphertext fails closed"); }
        catch (InvalidDataException) { Check(true, "tampered ciphertext fails closed"); }
    }

    File.WriteAllText(Path.Combine(directory, "yomori-mas.json"), "{bad");
    var broken = new TaskConfig { MasPlugin = "auto-mas-bettergi-adapter", ScriptPath = executable };
    try { broken.ReadMasProfileJson(); Check(false, "invalid legacy JSON fails closed"); }
    catch (InvalidDataException) { Check(true, "invalid legacy JSON fails closed"); }
}
finally
{
    Directory.Delete(directory, true);
}

try { new TaskConfig().SetMasProfileJson("not-json"); Check(false, "invalid profile rejected before encrypt"); }
catch (InvalidDataException) { Check(true, "invalid profile rejected before encrypt"); }
if (OperatingSystem.IsWindows())
{
    const string plain = "{\"script\":{},\"user\":{},\"plans\":{}}";
    var assigned = new TaskConfig { MasProfileJson = plain };
    Check(assigned.MasProfileJson is { Length: > 10 } && assigned.MasProfileJson != plain, "direct plaintext assignment is encrypted");
    Check(assigned.ReadMasProfileJson() == plain, "direct plaintext assignment roundtrips");

    var secretProfile = MasProfile.CreateDefault("OkNte", oknteExe, "异环", manifestOkNteSchema);
    secretProfile.AccountName = "隐藏账号-甲";
    secretProfile.AccountId = "id-one";
    secretProfile.AccountPassword = "zz" + "-alpha";
    secretProfile.AddAccount("隐藏账号-乙");
    secretProfile.AccountId = "id-two";
    secretProfile.AccountPassword = "zz-beta";
    var secretJson = secretProfile.ToJson();
    var secretTask = new TaskConfig { MasPlugin = "auto-mas-oknte-adapter", ScriptPath = oknteExe };
    secretTask.SetMasProfileJson(secretJson);
    var cipherBytes = Convert.FromBase64String(secretTask.MasProfileJson!);
    var cipherText = System.Text.Encoding.UTF8.GetString(cipherBytes);
    Check(!cipherText.Contains("隐藏账号-甲") && !cipherText.Contains("id-one") &&
          !cipherText.Contains("zz" + "-alpha") && !cipherText.Contains("zz-beta"),
        "multi-account credentials encrypted at rest");
    Check(secretTask.ReadMasProfileJson() == secretJson, "multi-account profile decrypts roundtrip");

    var previousResolver = MasProfile.PluginSchemaResolver;
    try
    {
        MasProfile.PluginSchemaResolver = name => name == "auto-mas-oknte-adapter"
            ? ("OkNte", manifestOkNteSchema)
            : null;
        var syncProfile = MasProfile.CreateDefault("OkNte", oknteExe, "异环", manifestOkNteSchema);
        syncProfile.Script["Script"]!["Custom"] = "keep";
        var syncTask = new TaskConfig { MasPlugin = "auto-mas-oknte-adapter", ScriptPath = oknteExe };
        syncTask.SetMasProfileJson(syncProfile.ToJson());
        var syncExe = Path.Combine(Path.GetTempPath(), "yomori-oknte-sync-" + Guid.NewGuid().ToString("N"), "ok-nte.exe");
        syncTask.ScriptPath = syncExe;
        syncTask.SynchronizeMasScriptRoot();
        var synced = MasProfile.Parse(syncTask.ReadMasProfileJson()!, "OkNte", manifestOkNteSchema);
        Check(synced.Script["Script"]!["ScriptPath"]!.GetValue<string>() == syncExe &&
              synced.Script["Info"]!["RootPath"]!.GetValue<string>() == Path.GetDirectoryName(syncExe),
            "TaskConfig sync writes both OkNte paths");
        Check(synced.Script["Script"]!["Custom"]!.GetValue<string>() == "keep",
            "TaskConfig path sync keeps unknown script fields");
    }
    finally
    {
        MasProfile.PluginSchemaResolver = previousResolver;
    }
}
var nonMas = new TaskConfig { ScriptPath = Path.Combine(Path.GetTempPath(), "missing", "BetterGI.exe") };
Check(nonMas.ReadMasProfileJson() is null, "non-MAS task has no profile");

void Rejects(Action action, string name)
{
    try { action(); }
    catch (InvalidDataException) { Check(true, name); return; }
    catch (Exception error) { throw new InvalidOperationException(name + ": " + error.GetType().Name); }
    throw new InvalidOperationException(name);
}

const string module = "probe_adapter";
const string scriptType = "Probe";
var pluginHash = new string('a', 64);
var schema = MasHostSchema.Parse(HostSchemaFrame(), module, scriptType, pluginHash,
    new[] { ("Info", "plan_mode") });
Check(schema.ScriptRoot == ("Info", "RootPath"), "host schema script root parsed");
Check(schema.ElevationFields.Contains(("Run", "UseAdmin")), "host schema elevation field parsed");
Check(schema.IdentityFields.Contains(("Info", "id")), "host schema identity field parsed");
Check(schema.AllowsWrite("script", "Run", "LastRun") && !schema.AllowsWrite("script", "Run", "lastrun"),
    "host writeback whitelist is exact and case-sensitive");
Check(schema.AllowsWrite("user", "Data", "ProxyTimes") && !schema.AllowsWrite("user", "Info", "id"),
    "host user writeback whitelist excludes unrelated groups");
Check(schema.ValidateValue("script", "Run", "LastRun", "ok") is null, "host script writeback accepts whitelisted value");
Check(schema.ValidateValue("script", "Run", "LastRun", 7) is not null, "host script writeback rejects wrong wire type");
Check(schema.ValidateValue("script", "Run", "Other", "ok") is not null, "host script writeback rejects unlisted field");
Check(schema.ValidateValue("script", "Other", "LastRun", "ok") is not null, "host script writeback rejects unlisted group");
Check(schema.ValidateValue("user", "Data", "ProxyTimes", 2) is null, "host user writeback accepts int");
Check(schema.ValidateValue("user", "Data", "ProxyTimes", "2") is not null, "host user writeback rejects string for int");
Check(schema.ValidateValue("user", "Data", "ProxyTimes", null) is not null, "host user writeback rejects null for non-nullable");
Check(schema.ValidateValue("user", "Data", "LastProxyDate", null) is null, "host user writeback accepts null for nullable");
Check(schema.ValidateValue("user", "Data", "ProxyTimes", new JsonObject()) is not null,
    "host user writeback rejects object for int");
Check(!schema.AllowsWrite("user", "Info", "name") && !schema.AllowsWrite("user", "Info", "password") &&
      !schema.AllowsWrite("user", "Info", "token") && !schema.AllowsWrite("user", "Info", "plan_mode"),
    "host user writeback blocks identity, credentials and controller account fields");
Check(schema.ValidateValue("user", "Info", "id", "u") is not null &&
      schema.ValidateValue("user", "Info", "name", "n") is not null &&
      schema.ValidateValue("user", "Info", "password", "p") is not null &&
      schema.ValidateValue("user", "Info", "plan_mode", "Fixed") is not null,
    "host user writeback validation rejects reserved account fields");

Rejects(() => MasHostSchema.Parse(HostSchemaFrame(), "other_adapter", scriptType, pluginHash),
    "host schema rejects module mismatch");
Rejects(() => MasHostSchema.Parse(HostSchemaFrame(), module, "Other", pluginHash),
    "host schema rejects script type mismatch");
Rejects(() => MasHostSchema.Parse(HostSchemaFrame(), module, scriptType, new string('b', 64)),
    "host schema rejects plugin hash mismatch");
var badVersion = HostSchemaFrame();
badVersion["schema"]!["version"] = 2;
Rejects(() => MasHostSchema.Parse(badVersion, module, scriptType, pluginHash),
    "host schema rejects unknown version");
var badWire = HostSchemaFrame();
badWire["schema"]!["writeback"]!["script"]!["Run"]!["LastRun"]!["wire"] = "bytes";
Rejects(() => MasHostSchema.Parse(badWire, module, scriptType, pluginHash),
    "host schema rejects unknown wire kind");
var badName = HostSchemaFrame();
badName["schema"]!["writeback"]!["user"]!["Data"]!["Bad-Name"] = Wire("string");
Rejects(() => MasHostSchema.Parse(badName, module, scriptType, pluginHash),
    "host schema rejects invalid writeback field name");

var projectedScript = schema.Project(new JsonObject
{
    ["Info"] = new JsonObject { ["RootPath"] = "redirected", ["Name"] = "任务", ["Secret"] = "drop" },
    ["Run"] = new JsonObject { ["UseAdmin"] = true, ["Limit"] = 3, ["Extra"] = "drop" },
    ["Other"] = new JsonObject { ["x"] = 1 }
}, script: true);
Check(projectedScript["Info"]?["RootPath"]?.GetValue<string>() == "redirected" &&
      projectedScript["Info"]?["Name"]?.GetValue<string>() == "任务" &&
      !projectedScript["Info"]!.AsObject().ContainsKey("Secret"), "host script projection drops unlisted fields");
Check(projectedScript["Run"]?["Limit"]?.GetValue<int>() == 3 &&
      !projectedScript["Run"]!.AsObject().ContainsKey("Extra"), "host script projection drops unlisted run fields");
Check(!projectedScript.ContainsKey("Other"), "host script projection drops unlisted group");

var projectedUser = schema.Project(new JsonObject
{
    ["Data"] = new JsonObject { ["ProxyTimes"] = 2, ["Password"] = "drop" },
    ["Info"] = new JsonObject { ["id"] = "u", ["name"] = "n", ["token"] = "drop" }
}, script: false);
Check(projectedUser["Data"]?["ProxyTimes"]?.GetValue<int>() == 2 &&
      !projectedUser["Data"]!.AsObject().ContainsKey("Password"), "host user projection drops unlisted fields");
Check(projectedUser["Info"]?["id"]?.GetValue<string>() == "u" &&
      !projectedUser["Info"]!.AsObject().ContainsKey("token"), "host user projection keeps identity only from allowlist");

var filteredUser = schema.FilterState(new JsonObject
{
    ["Data"] = new JsonObject
    {
        ["ProxyTimes"] = 4,
        ["LastProxyDate"] = "2026-12-19",
        ["Unknown"] = "drop",
        ["WrongType"] = 1
    },
    ["Other"] = new JsonObject { ["ProxyTimes"] = 9 }
}, "user");
Check(filteredUser["Data"]?["ProxyTimes"]?.GetValue<int>() == 4 &&
      filteredUser["Data"]?["LastProxyDate"]?.GetValue<string>() == "2026-12-19",
    "host user state filter keeps valid whitelisted fields");
Check(!filteredUser["Data"]!.AsObject().ContainsKey("Unknown") &&
      !filteredUser["Data"]!.AsObject().ContainsKey("WrongType") &&
      !filteredUser.ContainsKey("Other"), "host user state filter drops unlisted fields and groups");

var filteredScript = schema.FilterState(new JsonObject
{
    ["Run"] = new JsonObject { ["LastRun"] = "done", ["Extra"] = "drop" },
    ["Info"] = new JsonObject { ["RootPath"] = "drop" }
}, "script");
Check(filteredScript["Run"]?["LastRun"]?.GetValue<string>() == "done" &&
      !filteredScript["Run"]!.AsObject().ContainsKey("Extra") &&
      !filteredScript.ContainsKey("Info"), "host script state filter drops unlisted fields and groups");
var badTypeUser = schema.FilterState(new JsonObject
{
    ["Data"] = new JsonObject { ["ProxyTimes"] = "not-int" }
}, "user");
Check(!badTypeUser.ContainsKey("Data"), "host state filter drops wrong wire type");
var filteredSensitive = schema.FilterState(new JsonObject
{
    ["Info"] = new JsonObject
    {
        ["id"] = "u", ["name"] = "n", ["password"] = "p", ["token"] = "t", ["plan_mode"] = "Fixed"
    },
    ["Data"] = new JsonObject { ["ProxyTimes"] = 3 }
}, "user");
Check(filteredSensitive["Data"]?["ProxyTimes"]?.GetValue<int>() == 3 && !filteredSensitive.ContainsKey("Info"),
    "host user state filter drops credentials and controller account fields while keeping statistics");

Console.WriteLine($"PASS {assertions} assertions");
