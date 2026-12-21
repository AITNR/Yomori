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
    var previousWithHashResolver = MasProfile.PluginSchemaResolverWithHash;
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

        var fallbackCalls = 0;
        var legacyResolver = MasProfile.PluginSchemaResolver;
        MasProfile.PluginSchemaResolver = name =>
        {
            fallbackCalls++;
            return legacyResolver(name);
        };
        MasProfile.PluginSchemaResolverWithHash = (_, _) => null;
        Check(MasProfile.ResolvePluginSchema("auto-mas-oknte-adapter", new string('a', 64)) is null &&
              fallbackCalls == 0,
            "pinned schema mismatch does not fall back to latest resolver");
        MasProfile.PluginSchemaResolverWithHash = null;
        Check(MasProfile.ResolvePluginSchema("auto-mas-oknte-adapter", new string('a', 64)) is not null &&
              fallbackCalls == 1,
            "legacy resolver fallback applies only when hash resolver is unbound");
    }
    finally
    {
        MasProfile.PluginSchemaResolver = previousResolver;
        MasProfile.PluginSchemaResolverWithHash = previousWithHashResolver;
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
void RejectsWith(Action action, Type exceptionType, string name)
{
    try { action(); }
    catch (Exception error) when (error.GetType() == exceptionType) { Check(true, name); return; }
    catch (Exception error) { throw new InvalidOperationException(name + ": " + error.GetType().Name); }
    throw new InvalidOperationException(name);
}

var accountPasswordKey = MasEditorSchema.Legacy("BetterGI").AccountPasswordField;
Check(accountPasswordKey.Length > 0 && MasEditorSchema.IsSensitiveFieldName(accountPasswordKey),
    "legacy password field is sensitive");
Check(MasEditorSchema.IsSensitiveFieldName("apiToken") &&
      MasEditorSchema.IsSensitiveFieldName("CookieHeader") &&
      MasEditorSchema.IsSensitiveFieldName("用户密码") &&
      MasEditorSchema.IsSensitiveFieldName("访问令牌"),
    "sensitive field names are recognized");
Check(!MasEditorSchema.IsSensitiveFieldName("passive") &&
      !MasEditorSchema.IsSensitiveFieldName("bypass") &&
      !MasEditorSchema.IsSensitiveFieldName("note"),
    "passive and ordinary field names are not sensitive");

var declaredEditorJson = new JsonObject
{
    ["script_root_group"] = "Script",
    ["script_root_field"] = "RootPath",
    ["script_root_kind"] = "dir",
    ["script_name_group"] = "Info",
    ["script_name_field"] = "Name",
    ["account_group"] = "userinfo",
    ["account_name_field"] = "name",
    ["account_id_field"] = "id",
    ["account_" + accountPasswordKey + "_field"] = accountPasswordKey,
    ["account_enabled_field"] = "enabled",
    ["account_plan_field"] = "plan",
    ["account_plan_fixed"] = "Fixed",
    ["plan_name_group"] = "Info",
    ["plan_name_field"] = "Name",
    ["script_fields"] = new JsonArray(
        "Extras.Enabled",
        new JsonObject { ["path"] = "Extras.Countdown", ["kind"] = "integer", ["label"] = "倒计时" },
        new JsonObject
        {
            ["group"] = "Extras",
            ["field"] = "Mode",
            ["type"] = "select",
            ["options"] = new JsonArray("auto", "manual"),
        },
        new JsonObject { ["group"] = "Extras", ["field"] = "Payload", ["kind"] = "object" },
        new JsonObject { ["group"] = "Extras", ["field"] = "Token", ["kind"] = "string" },
        new JsonObject { ["group"] = "Extras", ["field"] = "Passive" },
        new JsonObject
        {
            ["group"] = "Extras",
            ["field"] = "SecretValue",
            ["secret"] = true,
            ["required"] = true,
        }),
    ["account_fields"] = new JsonArray(
        new JsonObject { ["group"] = "userinfo", ["field"] = "Limit", ["kind"] = "number" }),
    ["plan_fields"] = new JsonArray(
        new JsonObject
        {
            ["group"] = "Extra",
            ["field"] = "Mode",
            ["kind"] = "enum",
            ["options"] = new JsonArray("weekly", "daily"),
        }),
    ["fields"] = new JsonArray(
        new JsonObject
        {
            ["section"] = "account",
            ["path"] = "userinfo.Region",
            ["kind"] = "choice",
            ["options"] = new JsonArray("cn", "global"),
        },
        new JsonObject { ["section"] = "plan", ["path"] = "Info.Note" }),
};

var declaredSchema = MasEditorSchema.Parse(declaredEditorJson);
Check(declaredSchema is not null, "declarative editor schema parses");
Check(declaredSchema!.ScriptRootGroup == "Script" && declaredSchema.ScriptRootField == "RootPath" &&
      declaredSchema.HasScriptRoot && !declaredSchema.ScriptRootIsFile,
    "declarative script root parsed");
Check(declaredSchema.HasScriptName && declaredSchema.ScriptNamePath == "Info.Name" &&
      declaredSchema.AccountGroup == "userinfo" && declaredSchema.HasAccountId &&
      declaredSchema.AccountPasswordField == accountPasswordKey && declaredSchema.HasPlanMap,
    "declarative script name, account and plan fields parsed");
Check(declaredSchema.Fields.Count == 11, "declarative field lists are merged and deduplicated");
var declaredCountdown = declaredSchema.Fields.FirstOrDefault(field =>
    field.Section == "script" && field.Group == "Extras" && field.Field == "Countdown");
Check(declaredCountdown is { Kind: "int", Label: "倒计时" } &&
      declaredCountdown.Path == "Extras.Countdown" && declaredCountdown.DisplayLabel == "倒计时",
    "path string and integer field normalized");
var declaredMode = declaredSchema.Fields.First(field => field.Field == "Mode");
Check(declaredMode.Kind == "enum" && declaredMode.HasOptions &&
      declaredMode.Options.SequenceEqual(new[] { "auto", "manual" }),
    "enum options parsed");
var accountModeField = new MasConfigField
{
    Section = "account",
    Group = "info",
    Field = "mode",
    Kind = "enum",
    Options = new[] { "shared", "independent", "native" },
};
var accountModePresentation = MasEditorLocalization.Present(accountModeField);
Check(accountModePresentation.GroupLabel == "基本信息" &&
      accountModePresentation.Title == "账号模式" &&
      accountModePresentation.Description.Contains("共享账号共用"),
    "framework account mode displays localized title and description");
Check(accountModePresentation.Options.Select(option => option.Value)
        .SequenceEqual(new[] { "shared", "independent", "native" }) &&
      accountModePresentation.Options.Select(option => option.DisplayName)
        .SequenceEqual(new[] { "共享账号", "独立账号", "原生模式" }),
    "localized choices preserve original account mode values");
var previewChoice = MasEditorLocalization.PresentChoice(accountModeField, "preview", 4);
Check(previewChoice.Value == "preview" && previewChoice.DisplayName == "自定义选项 4",
    "unknown enum retains its raw value behind a Chinese fallback");
var unknownField = new MasConfigField
{
    Section = "script",
    Group = "future_group",
    Field = "internal_key",
    Kind = "string",
};
var unknownPresentation = MasEditorLocalization.Present(unknownField, 2, 2);
Check(unknownPresentation.Title == "文本配置项 2" &&
      unknownPresentation.GroupLabel == "其他设置 2" &&
      unknownPresentation.Description.Contains("原始内容") &&
      !unknownPresentation.Title.Contains("internal_key") &&
      unknownPresentation.InternalPath == "future_group.internal_key",
    "unknown fields use numbered Chinese fallbacks and retain diagnostic path");
var chineseField = new MasConfigField
{
    Section = "script",
    Group = "Run",
    Field = "Mode",
    Kind = "enum",
    Label = "自定义运行模式",
    Description = "插件自己的说明",
    Options = new[] { "fast", "safe" },
};
var chinesePresentation = MasEditorLocalization.Present(chineseField);
Check(chinesePresentation.Title == "自定义运行模式" &&
      chinesePresentation.Description == "插件自己的说明",
    "plugin supplied Chinese metadata is not overridden");
Check(chineseField.Options.SequenceEqual(new[] { "fast", "safe" }),
    "localization does not mutate protocol option values");
var planModeField = new MasConfigField
{
    Section = "plan",
    Group = "Info",
    Field = "Mode",
    Kind = "enum",
    Options = new[] { "ALL", "Weekly", "Rotate" },
};
Check(MasEditorLocalization.Present(planModeField).Options
        .Select(option => option.DisplayName)
        .SequenceEqual(new[] { "全部计划", "每周计划", "轮换计划" }),
    "known plan modes display in Chinese");

var localizedEditorJson = (JsonObject)declaredEditorJson.DeepClone();
var localizedEditorField = localizedEditorJson["script_fields"]!.AsArray()
    .OfType<JsonObject>()
    .First(node => node["field"]?.GetValue<string>() == "Mode");
localizedEditorField["label_i18n"] = new JsonObject { ["zh-CN"] = "运行模式（本地化）" };
localizedEditorField["description_i18n"] = new JsonObject { ["zh-CN"] = "插件提供的中文说明。" };
localizedEditorField["group_label_i18n"] = new JsonObject { ["zh-CN"] = "扩展设置" };
localizedEditorField["option_labels"] = new JsonObject
{
    ["zh-CN"] = new JsonObject { ["auto"] = "自动", ["manual"] = "手动" }
};
var localizedSchema = MasEditorSchema.Parse(localizedEditorJson);
var localizedModeField = localizedSchema!.Fields.First(
    field => field.Section == "script" && field.Field == "Mode");
Check(localizedModeField is
      {
          ChineseLabel: "运行模式（本地化）",
          ChineseDescription: "插件提供的中文说明。",
          ChineseGroupLabel: "扩展设置",
      } &&
      localizedModeField.Options.SequenceEqual(new[] { "auto", "manual" }) &&
      localizedModeField.ChineseOptionLabels.TryGetValue("AUTO", out var parsedAuto) &&
      parsedAuto == "自动",
    "optional Chinese field metadata parses while original enum values stay unchanged");

var localizedSchemaAgain = MasEditorSchema.Parse(localizedSchema.ToJsonObject());
var localizedModeAgain = localizedSchemaAgain!.Fields.First(
    field => field.Section == "script" && field.Field == "Mode");
Check(localizedModeAgain.ChineseLabel == "运行模式（本地化）" &&
      localizedModeAgain.ChineseDescription == "插件提供的中文说明。" &&
      localizedModeAgain.ChineseGroupLabel == "扩展设置" &&
      localizedModeAgain.ChineseOptionLabels.TryGetValue("AUTO", out var localizedAuto) &&
      localizedAuto == "自动",
    "optional Chinese field metadata roundtrips and resolves values case-insensitively");

var invalidLocalizationJson = (JsonObject)declaredEditorJson.DeepClone();
var invalidLocalizationField = invalidLocalizationJson["script_fields"]!.AsArray()
    .OfType<JsonObject>()
    .First(node => node["field"]?.GetValue<string>() == "Mode");
invalidLocalizationField["label_i18n"] = "not-an-object";
invalidLocalizationField["description_i18n"] = new JsonObject { ["zh-CN"] = new string('长', 241) };
invalidLocalizationField["option_labels"] = new JsonObject
{
    ["zh-CN"] = new JsonObject { ["auto"] = new string('长', 121), ["unknown"] = "忽略" }
};
var invalidLocalizedSchema = MasEditorSchema.Parse(invalidLocalizationJson);
var invalidLocalizedMode = invalidLocalizedSchema!.Fields.First(
    field => field.Section == "script" && field.Field == "Mode");
Check(invalidLocalizedMode.ChineseLabel == string.Empty &&
      invalidLocalizedMode.ChineseDescription == string.Empty &&
      invalidLocalizedMode.ChineseOptionLabels.Count == 0 &&
      invalidLocalizedMode.Options.SequenceEqual(new[] { "auto", "manual" }),
    "invalid or oversized localization metadata is ignored without breaking the schema");

var fallbackOptionLocalizationJson = (JsonObject)declaredEditorJson.DeepClone();
var fallbackOptionLocalizationField = fallbackOptionLocalizationJson["script_fields"]!.AsArray()
    .OfType<JsonObject>()
    .First(node => node["field"]?.GetValue<string>() == "Mode");
fallbackOptionLocalizationField["option_labels"] = new JsonObject
{
    ["zh-CN"] = new JsonObject { ["unknown"] = "无效条目" },
    ["zh_CN"] = new JsonObject { ["auto"] = "自动（回退）" }
};
var fallbackOptionSchema = MasEditorSchema.Parse(fallbackOptionLocalizationJson);
var fallbackOptionMode = fallbackOptionSchema!.Fields.First(
    field => field.Section == "script" && field.Field == "Mode");
Check(fallbackOptionMode.ChineseOptionLabels.Count == 1 &&
      fallbackOptionMode.ChineseOptionLabels.TryGetValue("AUTO", out var fallbackAuto) &&
      fallbackAuto == "自动（回退）",
    "option labels use the first Chinese locale with at least one valid entry");

var localizedCountdownPresentation = MasEditorLocalization.Present(
    localizedModeField, pluginId: "probe_adapter");
Check(localizedCountdownPresentation.Title == "运行模式（本地化）" &&
      localizedCountdownPresentation.Description == "插件提供的中文说明。" &&
      localizedCountdownPresentation.GroupLabel == "扩展设置",
    "plugin supplied localized metadata takes precedence in presentation");
Check(localizedCountdownPresentation.Options[0] is
      { Value: "auto", DisplayName: "自动", UsedGenericLabel: false },
    "localized enum labels retain raw protocol values");

var caseInsensitiveChoice = MasEditorLocalization.PresentChoice(
    new MasConfigField
    {
        Section = "account",
        Group = "INFO",
        Field = "MODE",
        Kind = "enum",
        Options = new[] { "Shared", "Independent", "Native" },
    },
    "SHARED",
    pluginId: "unknown_adapter");
Check(caseInsensitiveChoice.Value == "SHARED" &&
      caseInsensitiveChoice.DisplayName == "共享账号" &&
      !caseInsensitiveChoice.UsedGenericLabel,
    "enum lookup is case-insensitive and preserves the original configured value");

var genericChoice = MasEditorLocalization.PresentChoice(accountModeField, "preview", 3);
Check(genericChoice is { Value: "preview", DisplayName: "自定义选项 3", UsedGenericLabel: true },
    "unknown enum values are marked as generic while retaining the original value");

var fallbackGroupFields = new[]
{
    unknownField,
    new MasConfigField
    {
        Section = "script",
        Group = "future_group",
        Field = "another_key",
        Kind = "bool",
    },
    new MasConfigField
    {
        Section = "script",
        Group = "second_future_group",
        Field = "third_key",
        Kind = "int",
    },
};
var fallbackGroupOrdinals = MasEditorLocalization.BuildGenericGroupOrdinals(fallbackGroupFields);
Check(fallbackGroupOrdinals["future_group"] == 1 &&
      fallbackGroupOrdinals["second_future_group"] == 2,
    "unknown group numbers are assigned once per distinct group");

var rawGroupTitles = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
{
    ["probe_adapter"] = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Info"] = "基本信息",
        ["info"] = "重复信息",
        ["Game"] = "游戏配置",
        ["game"] = "重复游戏",
    },
};
var deduplicatedGroupTitles = MasEditorLocalizationCatalog.BuildGroupTitles(rawGroupTitles);
Check(deduplicatedGroupTitles["probe_adapter"].Count == 2 &&
      deduplicatedGroupTitles["probe_adapter"]["INFO"] == "基本信息" &&
      deduplicatedGroupTitles["probe_adapter"]["GAME"] == "游戏配置",
    "group titles are deduplicated case-insensitively during catalog generation");
Check(MasEditorLocalizationCatalog.GroupTitles.All(plugin =>
      plugin.Value.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == plugin.Value.Count),
    "generated catalog group titles contain no case-insensitive duplicate keys");

var fixturePath = Path.Combine(
    AppContext.BaseDirectory, "Fixtures", "mas-editor-schema-dev.json");
Check(File.Exists(fixturePath), "fixed plugin dev schema fixture is available");
var devSchemaFixture = JsonNode.Parse(File.ReadAllText(fixturePath))!;
var fixedPlugins = devSchemaFixture["plugins"]!.AsArray();
Check(fixedPlugins.Count == 16, "fixed plugin inventory contains all 16 trusted entries");
var devPluginCount = 0;
var pinnedOnlyPluginCount = 0;
var coverageFields = 0;
var coverageChoices = 0;
var missingLocalizations = new List<string>();
foreach (var pluginNode in fixedPlugins)
{
    var plugin = pluginNode!.AsObject();
    var pluginModule = plugin["module"]!.GetValue<string>();
    var branch = plugin["branch"]!.GetValue<string>();
    if (branch == "dev") devPluginCount++;
    else if (branch == "pinned-only") pinnedOnlyPluginCount++;
    foreach (var fieldNode in plugin["fields"]!.AsArray())
    {
        var item = fieldNode!.AsObject();
        var options = item["options"]?.AsArray()
            .Select(option => option!.GetValue<string>())
            .ToArray() ?? Array.Empty<string>();
        var field = new MasConfigField
        {
            Section = item["section"]!.GetValue<string>(),
            Group = item["group"]!.GetValue<string>(),
            Field = item["field"]!.GetValue<string>(),
            Kind = item["kind"]!.GetValue<string>(),
            Description = item["description"]?.GetValue<string>() ?? string.Empty,
            Options = options,
        };
        coverageFields++;
        var presentation = MasEditorLocalization.Present(field, pluginId: pluginModule);
        var key = $"{field.Section}/{field.Group}/{field.Field}";
        if (presentation.UsedGenericTitle)
            missingLocalizations.Add($"{pluginModule} {key} title");
        if (presentation.UsedGenericGroup)
            missingLocalizations.Add($"{pluginModule} {key} group");
        if (presentation.UsedGenericDescription)
            missingLocalizations.Add($"{pluginModule} {key} description");
        foreach (var choice in presentation.Options)
        {
            coverageChoices++;
            if (choice.UsedGenericLabel)
                missingLocalizations.Add($"{pluginModule} {key}={choice.Value} choice");
        }
    }
}
Check(devPluginCount == 3 && pinnedOnlyPluginCount == 13,
    "schema fixture records three available dev branches and thirteen pinned-only plugins");
Check(coverageFields == 709 && coverageChoices == 732,
    "schema fixture contains all 709 fields and 732 enum values from the fixed sources");
Check(missingLocalizations.Count == 0,
    "fixed plugin dev schema coverage has explicit Chinese titles, groups, descriptions and choices" +
    (missingLocalizations.Count == 0 ? string.Empty : ": " + string.Join("; ", missingLocalizations.Take(12))));

Check(declaredSchema.Fields.First(field => field.Field == "Payload").Kind == "json",
    "object field normalized to json");
Check(declaredSchema.Fields.First(field => field.Field == "Token") is { Kind: "secret", Secret: true },
    "sensitive field name becomes secret");
Check(declaredSchema.Fields.First(field => field.Field == "Passive") is { Kind: "string", Secret: false },
    "passive field stays ordinary string");
Check(declaredSchema.Fields.First(field => field.Field == "SecretValue") is
      { Kind: "secret", Secret: true, Required: true },
    "secret and required metadata preserved");
Check(declaredSchema.Fields.First(field => field.Field == "Region") is
      { Section: "account", Kind: "enum" },
    "sectioned fields entry parsed");
Check(declaredSchema.Fields.Any(field => field.Section == "plan" && field.Field == "Note"),
    "plan declared field parsed");

var missingAccountName = (JsonObject)declaredEditorJson.DeepClone();
missingAccountName.Remove("account_name_field");
Check(MasEditorSchema.Parse(missingAccountName) is null, "schema without account name rejected");
var badRootKind = (JsonObject)declaredEditorJson.DeepClone();
badRootKind["script_root_kind"] = "archive";
Check(MasEditorSchema.Parse(badRootKind) is null, "unknown script root kind rejected");
var badPair = (JsonObject)declaredEditorJson.DeepClone();
badPair["plan_name_field"] = "";
Check(MasEditorSchema.Parse(badPair) is null, "partial plan name path rejected");
var badFieldName = (JsonObject)declaredEditorJson.DeepClone();
badFieldName["account_id_field"] = "bad-id";
Check(MasEditorSchema.Parse(badFieldName) is null, "invalid account field name rejected");

var declaredJson =
    "{\"script\":{\"Script\":{\"RootPath\":\"C:\\\\Probe\"},\"Info\":{\"Name\":\"示例\"}," +
    "\"Extras\":{\"Enabled\":false,\"Countdown\":5,\"Token\":\"tok\",\"Passive\":true,\"Unknown\":\"u\"}," +
    "\"Unmanaged\":{\"Flag\":true}}," +
    "\"users\":{\"" + accountA + "\":{\"userinfo\":{\"name\":\"甲\",\"id\":\"id-a\"," +
    "\"enabled\":true,\"plan\":\"Fixed\",\"Limit\":2,\"Extra\":\"a\"},\"Notes\":{\"Keep\":1}}," +
    "\"" + accountB + "\":{\"userinfo\":{\"name\":\"乙\",\"id\":\"id-b\"," +
    "\"enabled\":true,\"plan\":\"Fixed\",\"Limit\":3}}}," +
    "\"user\":{\"userinfo\":{\"name\":\"甲\"}},\"plans\":{}}";
var declaredProfile = MasProfile.Parse(declaredJson, "Probe", declaredSchema);
Check(declaredProfile.SelectedAccountId == accountA && declaredProfile.AccountName == "甲" &&
      declaredProfile.AccountId == "id-a" && declaredProfile.AccountCount == 2,
    "declarative profile reads accounts");

var discoveredScriptFields = declaredProfile.AvailableScriptFields;
Check(discoveredScriptFields.Any(field => field.Group == "Extras" && field.Field == "Countdown" &&
                                          field.Kind == "int" && field.Label == "倒计时"),
    "discovered script field keeps declaration");
Check(discoveredScriptFields.Any(field => field.Field == "Mode" && field.Kind == "enum" &&
                                          field.Options.Length == 2),
    "missing declared field is still editable");
Check(discoveredScriptFields.Any(field => field.Field == "Token" && field.Kind == "secret") &&
      discoveredScriptFields.Any(field => field.Field == "Passive" && !field.Secret),
    "discovered script fields distinguish secret and passive values");
Check(discoveredScriptFields.Any(field => field.Group == "Unmanaged" && field.Field == "Flag" &&
                                          field.Kind == "bool") &&
      discoveredScriptFields.Any(field => field.Group == "Extras" && field.Field == "Unknown"),
    "existing JSON fields are discovered alongside declarations");
Check(!discoveredScriptFields.Any(field =>
        (field.Group == "Script" && field.Field == "RootPath") ||
        (field.Group == "Info" && field.Field == "Name")),
    "managed script root and name fields are excluded");

var discoveredAccountFields = declaredProfile.AvailableAccountFields;
Check(discoveredAccountFields.Any(field => field.Group == "userinfo" && field.Field == "Limit" &&
                                           field.Kind == "number") &&
      discoveredAccountFields.Any(field => field.Group == "userinfo" && field.Field == "Region" &&
                                           field.Kind == "enum") &&
      discoveredAccountFields.Any(field => field.Group == "userinfo" && field.Field == "Extra"),
    "account declared and existing fields are discovered");
Check(discoveredAccountFields.Any(field => field.Group == "Notes" && field.Field == "Keep" &&
                                           field.Kind == "int"),
    "unknown account groups remain discoverable");
var managedAccountFields = new[]
{
    "name", "id", "enabled", "plan", accountPasswordKey,
};
Check(!discoveredAccountFields.Any(field =>
        field.Group == "userinfo" && managedAccountFields.Contains(field.Field)),
    "managed account fields are excluded");

Check(declaredProfile.GetConfigValue("script", "Extras", "Countdown")?.GetValue<int>() == 5 &&
      declaredProfile.GetConfigValue("account", "userinfo", "Limit")?.GetValue<int>() == 2,
    "config values are read from script and current account");
declaredProfile.SetConfigValue("account", "userinfo", "Limit", 20);
declaredProfile.SetConfigValue("account", "userinfo", "OnlyA", "a");
declaredProfile.SetConfigValue("script", "Extras", "Nested", new JsonObject { ["keep"] = 1 });
var nestedCopy = declaredProfile.GetConfigValue("script", "Extras", "Nested")!.AsObject();
nestedCopy["keep"] = 2;
Check(declaredProfile.GetConfigValue("account", "userinfo", "Limit")?.GetValue<int>() == 20 &&
      declaredProfile.GetConfigValue("script", "Extras", "Nested")!.AsObject()["keep"]!.GetValue<int>() == 1,
    "config values are isolated per account and returned as clones");
Check(declaredProfile.SelectAccount(accountB) && declaredProfile.AccountName == "乙" &&
      declaredProfile.GetConfigValue("account", "userinfo", "Limit")?.GetValue<int>() == 3 &&
      declaredProfile.GetConfigValue("account", "userinfo", "OnlyA") is null &&
      !declaredProfile.AvailableAccountFields.Any(field => field.Field == "OnlyA"),
    "switching account isolates declared and existing account fields");
declaredProfile.SetConfigValue("account", "userinfo", "OnlyB", "b");
Check(declaredProfile.SelectAccount(accountA) &&
      declaredProfile.GetConfigValue("account", "userinfo", "OnlyB") is null &&
      declaredProfile.GetConfigValue("account", "userinfo", "OnlyA")?.GetValue<string>() == "a",
    "account values roundtrip independently");
declaredProfile.SetConfigValue("account", "userinfo", "OnlyA", null);
declaredProfile.SetConfigValue("script", "Extras", "Countdown", null);
Check(declaredProfile.GetConfigValue("account", "userinfo", "OnlyA") is null &&
      declaredProfile.GetConfigValue("script", "Extras", "Countdown") is null,
    "null config value removes field");
Rejects(() => declaredProfile.GetConfigValue("plan", "Extras", "Countdown"),
    "GetConfigValue rejects unknown section");
Rejects(() => declaredProfile.GetConfigValue("script", "bad-group", "Countdown"),
    "GetConfigValue rejects invalid group");
Rejects(() => declaredProfile.GetConfigValue("script", "Extras", "bad-field"),
    "GetConfigValue rejects invalid field");
Rejects(() => declaredProfile.SetConfigValue("plan", "Extras", "Countdown", 1),
    "SetConfigValue rejects unknown section");
Rejects(() => declaredProfile.SetConfigValue("script", "Extras", "bad-field", 1),
    "SetConfigValue rejects invalid field");

var planA = declaredProfile.AddPlan("计划甲");
var planB = declaredProfile.AddPlan("计划乙");
var planFieldsA = declaredProfile.AvailablePlanFields(planA);
Check(planFieldsA.Any(field => field.Section == "plan" && field.Group == "Info" &&
                               field.Field == "Note" && field.Kind == "string") &&
      planFieldsA.Any(field => field.Group == "Extra" && field.Field == "Mode" &&
                               field.Kind == "enum" && field.Options.Length == 2) &&
      !planFieldsA.Any(field => field.Group == "Info" && field.Field == "Name"),
    "plan declared fields are editable and plan name stays managed");
declaredProfile.SetPlanConfigValue(planA, "Info", "Note", "甲备注");
declaredProfile.SetPlanConfigValue(planA, "Extra", "Custom", true);
declaredProfile.SetPlanConfigValue(planB, "Info", "Note", "乙备注");
Check(declaredProfile.GetPlanConfigValue(planA, "Info", "Note")?.GetValue<string>() == "甲备注" &&
      declaredProfile.GetPlanConfigValue(planB, "Info", "Note")?.GetValue<string>() == "乙备注" &&
      declaredProfile.GetPlanConfigValue(planB, "Extra", "Custom") is null,
    "plan field values stay isolated per plan");
Check(declaredProfile.AvailablePlanFields(planA).Any(field => field.Group == "Extra" &&
                                                             field.Field == "Custom" &&
                                                             field.Kind == "bool") &&
      declaredProfile.AvailablePlanFields("missing-plan").Count == 0,
    "plan fields discover existing JSON fields and missing plans return none");
declaredProfile.SetPlanJson(planB,
    "{\"Info\":{\"Name\":\"计划乙\",\"Note\":\"旧值\",\"Keep\":1}," +
    "\"Extra\":{\"Unknown\":\"u\",\"Flag\":false}}");
declaredProfile.SetPlanConfigValue(planB, "Info", "Note", "新值");
var planBJson = JsonNode.Parse(declaredProfile.GetPlanJson(planB))!.AsObject();
Check(planBJson["Info"]!["Note"]!.GetValue<string>() == "新值" &&
      planBJson["Info"]!["Keep"]!.GetValue<int>() == 1 &&
      planBJson["Extra"]!["Unknown"]!.GetValue<string>() == "u" &&
      planBJson["Extra"]!["Flag"]!.GetValue<bool>() == false,
    "plan field edits preserve unknown fields when plans JSON is edited");
declaredProfile.SetPlanConfigValue(planB, "Extra", "Unknown", null);
Check(JsonNode.Parse(declaredProfile.GetPlanJson(planB))!["Extra"]!["Unknown"] is null &&
      JsonNode.Parse(declaredProfile.GetPlanJson(planB))!["Extra"]!["Flag"]!.GetValue<bool>() == false,
    "null plan field removes only that field");
var planJson = JsonNode.Parse(declaredProfile.ToJson())!.AsObject();
var accountScope = planJson["users"]!.ToJsonString() + planJson["user"]!.ToJsonString();
Check(!accountScope.Contains("甲备注") && !accountScope.Contains("乙备注") &&
      declaredProfile.User["userinfo"]!["Note"] is null &&
      !declaredProfile.AvailableAccountFields.Any(field => field.Group == "Info" && field.Field == "Note"),
    "plan fields are never written into accounts");
Check(declaredProfile.SelectAccount(accountB) &&
      declaredProfile.GetPlanConfigValue(planA, "Info", "Note")?.GetValue<string>() == "甲备注" &&
      declaredProfile.SelectAccount(accountA),
    "switching accounts keeps shared plan field values");
Rejects(() => declaredProfile.GetPlanConfigValue("missing-plan", "Info", "Note"),
    "GetPlanConfigValue rejects missing plan");
Rejects(() => declaredProfile.SetPlanConfigValue("missing-plan", "Info", "Note", "x"),
    "SetPlanConfigValue rejects missing plan");
Rejects(() => declaredProfile.SetPlanConfigValue(planA, "bad-group", "Note", "x"),
    "SetPlanConfigValue rejects invalid plan group");
Rejects(() => declaredProfile.SetPlanConfigValue(planA, "Info", "bad-field", "x"),
    "SetPlanConfigValue rejects invalid plan field");

Check(declaredProfile.ScriptName == "示例", "script name reads declared field");
declaredProfile.ScriptName = "改名";
declaredProfile.SetScriptRootPath(@"D:\ProbeScripts");
Check(declaredProfile.ScriptName == "改名" &&
      declaredProfile.ScriptRootValue == @"D:\ProbeScripts" &&
      declaredProfile.GetConfigValue("script", "Script", "RootPath")?.GetValue<string>() == @"D:\ProbeScripts",
    "script name and root write declared fields");

var emittedEditor = declaredSchema.ToJsonObject();
var parsedEditor = MasEditorSchema.Parse(emittedEditor);
Check(parsedEditor is not null && parsedEditor.Fields.Count == declaredSchema.Fields.Count,
    "editor schema metadata roundtrips");
Check(parsedEditor!.ScriptRootGroup == "Script" && parsedEditor.ScriptRootField == "RootPath" &&
      parsedEditor.AccountPasswordField == accountPasswordKey &&
      parsedEditor.HasPlanMap && parsedEditor.PlanNameField == "Name",
    "editor schema locations roundtrip");
Check(parsedEditor.Fields.First(field => field.Field == "Countdown") is
      { Kind: "int", Label: "倒计时" },
    "editor field kind and label roundtrip");
Check(parsedEditor.Fields.First(field => field.Field == "Mode").Options
        .SequenceEqual(new[] { "auto", "manual" }),
    "editor enum options roundtrip");
Check(parsedEditor.Fields.First(field => field.Field == "SecretValue") is
      { Kind: "secret", Secret: true, Required: true },
    "editor secret and required flags roundtrip");

var bulkEditorJson = (JsonObject)declaredEditorJson.DeepClone();
bulkEditorJson.Remove("script_fields");
bulkEditorJson.Remove("account_fields");
bulkEditorJson.Remove("plan_fields");
var bulkEditorFields = new JsonArray();
for (var index = 0; index < 314; index++)
{
    bulkEditorFields.Add(new JsonObject
    {
        ["section"] = "script",
        ["group"] = "Bulk",
        ["field"] = $"Field{index:000}",
        ["kind"] = "string",
    });
}
bulkEditorFields.Add(new JsonObject
{
    ["section"] = "script",
    ["group"] = "Bulk",
    ["field"] = "DynamicAccessToken315",
    ["kind"] = "string",
});
bulkEditorJson["fields"] = bulkEditorFields;
var bulkSchema = MasEditorSchema.Parse(bulkEditorJson);
Check(bulkSchema is not null && bulkSchema.Fields.Count == 315,
    "315 declared fields parse without truncation");
var bulkTrailing = bulkSchema!.Fields[314];
Check(bulkTrailing is { Group: "Bulk", Field: "DynamicAccessToken315", Kind: "secret", Secret: true },
    "315th declared field keeps trailing dynamic secret classification");
var bulkEmitted = bulkSchema.ToJsonObject();
var bulkEmittedFields = bulkEmitted["fields"] as JsonArray;
Check(bulkEmittedFields is not null && bulkEmittedFields.Count == 315 &&
      bulkEmittedFields[314]!["secret"]?.GetValue<bool>() == true,
    "315 declared fields serialize without truncation and keep secret flag");
var bulkSchemaRoundtrip = MasEditorSchema.Parse(bulkEmitted);
Check(bulkSchemaRoundtrip is not null && bulkSchemaRoundtrip.Fields.Count == 315 &&
      bulkSchemaRoundtrip.Fields[314] is
          { Field: "DynamicAccessToken315", Kind: "secret", Secret: true },
    "315 declared fields roundtrip through schema JSON");

var bulkScript = new JsonObject
{
    ["Script"] = new JsonObject { ["RootPath"] = @"D:\BulkProbe" },
    ["Info"] = new JsonObject { ["Name"] = "批量探针" },
    ["Bulk"] = new JsonObject(),
};
var bulkScriptGroup = bulkScript["Bulk"]!.AsObject();
for (var index = 0; index < 314; index++) bulkScriptGroup[$"Field{index:000}"] = $"value-{index}";
bulkScriptGroup["DynamicAccessToken315"] = "secret-tail";
var bulkProfileJson = new JsonObject
{
    ["script"] = bulkScript,
    ["plans"] = new JsonObject(),
}.ToJsonString();
var bulkProfile = MasProfile.Parse(bulkProfileJson, "Probe", bulkSchema);
var bulkDiscovered = bulkProfile.AvailableScriptFields;
Check(bulkDiscovered.Count == 315 &&
      bulkDiscovered[314] is { Field: "DynamicAccessToken315", Kind: "secret", Secret: true },
    "315 discovered script fields keep trailing dynamic secret");
var bulkProfileRoundtrip = MasProfile.Parse(bulkProfile.ToJson(), "Probe", bulkSchema);
var bulkRediscovered = bulkProfileRoundtrip.AvailableScriptFields;
Check(bulkRediscovered.Count == 315 &&
      bulkRediscovered[314] is { Field: "DynamicAccessToken315", Kind: "secret", Secret: true } &&
      bulkProfileRoundtrip.GetConfigValue("script", "Bulk", "DynamicAccessToken315")?.GetValue<string>() ==
      "secret-tail",
    "315 fields roundtrip through profile JSON and discovery");

var bulkPlanProfile = MasProfile.CreateDefault("Probe", null, null, MasEditorSchema.Legacy("Probe"));
var bulkPlanId = bulkPlanProfile.AddPlan("批量计划");
var bulkPlanGroup = new JsonObject();
for (var index = 0; index < 314; index++) bulkPlanGroup[$"Field{index:000}"] = $"plan-{index}";
bulkPlanGroup["DynamicAccessToken315"] = "plan-secret-tail";
bulkPlanProfile.Plans[bulkPlanId]!.AsObject()["Bulk"] = bulkPlanGroup;
var bulkPlanFields = bulkPlanProfile.AvailablePlanFields(bulkPlanId);
Check(bulkPlanFields.Count == 315 &&
      bulkPlanFields[314] is { Field: "DynamicAccessToken315", Kind: "secret", Secret: true },
    "315 plan fields keep trailing dynamic secret");

var oversizedEditorJson = (JsonObject)bulkEditorJson.DeepClone();
var oversizedEditorFields = oversizedEditorJson["fields"]!.AsArray();
for (var index = 315; index <= MasEditorSchema.MaxFields; index++)
{
    oversizedEditorFields.Add(new JsonObject
    {
        ["section"] = "script",
        ["group"] = "Bulk",
        ["field"] = $"Overflow{index:0000}",
        ["kind"] = "string",
    });
}
RejectsWith(() => MasEditorSchema.Parse(oversizedEditorJson), typeof(InvalidOperationException),
    "schema parse rejects more than 1024 declared fields");
var oversizedSchema = new MasEditorSchema
{
    Fields = Enumerable.Range(0, MasEditorSchema.MaxFields + 1)
        .Select(index => new MasConfigField
        {
            Section = "script",
            Group = "Bulk",
            Field = $"Field{index:0000}",
            Kind = "string",
        })
        .ToArray(),
};
RejectsWith(() => oversizedSchema.ToJsonObject(), typeof(InvalidOperationException),
    "editor serialization rejects more than 1024 declared fields");

var oversizedScriptRoot = new JsonObject
{
    ["script"] = new JsonObject { ["Bulk"] = new JsonObject() },
    ["plans"] = new JsonObject(),
};
var oversizedScriptGroup = oversizedScriptRoot["script"]!["Bulk"]!.AsObject();
for (var index = 0; index <= MasEditorSchema.MaxFields; index++)
    oversizedScriptGroup[$"Field{index:0000}"] = "v";
var oversizedScriptProfile = MasProfile.Parse(oversizedScriptRoot.ToJsonString(), "Probe",
    MasEditorSchema.Legacy("Probe"));
RejectsWith(() => { _ = oversizedScriptProfile.AvailableScriptFields; }, typeof(InvalidDataException),
    "script discovery rejects more than 1024 fields");

var oversizedPlanProfile = MasProfile.CreateDefault("Probe", null, null, MasEditorSchema.Legacy("Probe"));
var oversizedPlanId = oversizedPlanProfile.AddPlan("超限计划");
var oversizedPlanGroup = new JsonObject();
for (var index = 0; index <= MasEditorSchema.MaxFields; index++)
    oversizedPlanGroup[$"Field{index:0000}"] = "v";
oversizedPlanProfile.Plans[oversizedPlanId]!.AsObject()["Bulk"] = oversizedPlanGroup;
RejectsWith(() => { _ = oversizedPlanProfile.AvailablePlanFields(oversizedPlanId); },
    typeof(InvalidDataException), "plan discovery rejects more than 1024 fields");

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
