using System.Text.Json.Nodes;
using Yomori.Models;

var assertions = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    assertions++;
    Console.WriteLine($"PASS {name}");
}

static string Json(TaskConfig task) => task.ReadMasProfileJson() ?? "{}";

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
}
var nonMas = new TaskConfig { ScriptPath = Path.Combine(Path.GetTempPath(), "missing", "BetterGI.exe") };
Check(nonMas.ReadMasProfileJson() is null, "non-MAS task has no profile");

Console.WriteLine($"PASS {assertions} assertions");
