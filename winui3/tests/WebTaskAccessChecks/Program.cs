using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using Yomori.Contracts;
using static Yomori.Contracts.WebTaskControlAction;
using static Yomori.Contracts.WebTaskEditAction;

var checks = 0;
void Check(bool ok, string label)
{
    checks++;
    if (!ok) throw new InvalidOperationException(label);
}

var now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
var clock = new TestClock(now);
var workspace = Guid.NewGuid();
var device = Guid.NewGuid();
var epoch = Guid.NewGuid();
var id = Guid.NewGuid();
var access = new WebTaskAccess(WebTaskAccess.CurrentVersion, workspace, device, epoch, id, now.AddMinutes(15),
    [new("one", "a", true, true, false), new("one", "b", true, false, false),
     new("one", "", true, true, true), new("two", "a", false, false, true)],
    [new("daily", "one", "a", ["first", "last"], true, false, true),
     new("week-0", "one", "a", ["first"], false, true, false),
     new("2027-01-01", "one", "", ["first"], false, true, true)]);
var bytes = access.ToUtf8();
var json = Encoding.UTF8.GetString(bytes);
Check(WebTaskAccess.TryRead(bytes, now, out var roundTrip) && roundTrip.ToUtf8().SequenceEqual(bytes), "round trip");
Check(json.Contains("\"channel\":\"\"") && !json.Contains("revoked", StringComparison.OrdinalIgnoreCase), "explicit local, no token");
Check(WebTaskAccess.TryRead((access with { Arrangement = [] }).ToUtf8(), now, out _), "control alone");
Check(WebTaskAccess.TryRead((access with { Control = [] }).ToUtf8(), now, out _), "edits alone");
Check(!WebTaskAccess.TryRead(bytes, access.ExpiresAt, out var expired) && expired == null, "exact expiry");
Check(WebTaskAccess.TryRead(bytes, access.ExpiresAt.AddTicks(-1), out _), "last valid tick");
Check(access.ToString() == nameof(WebTaskAccess) && access.Control[0].ToString() == nameof(WebTaskQueueAccess) &&
    access.Arrangement[0].ToString() == nameof(WebTaskEditAccess), "diagnostics omit approval contents");
foreach (var invalid in new[] { access with { Control = default }, access with { Arrangement = [null!] },
    access with { DeviceId = Guid.Empty }, access with { Control = [], Arrangement = [] } })
{
    var rejected = false;
    try { invalid.ToUtf8(); }
    catch (InvalidOperationException) { rejected = true; }
    Check(rejected, "malformed typed approval rejected on write");
}

void Reject(byte[] input, string label) => Check(!WebTaskAccess.TryRead(input, now, out var result) && result == null, label);
void Change(Action<JsonObject> change, string label)
{
    var root = JsonNode.Parse(bytes)!.AsObject();
    change(root);
    Reject(Encoding.UTF8.GetBytes(root.ToJsonString()), label);
}
JsonObject Row(JsonObject root, string section) => section == "root" ? root : root[section]![0]!.AsObject();
foreach (var section in new[] { "root", "control", "arrangement" })
{
    foreach (var key in Row(JsonNode.Parse(bytes)!.AsObject(), section).Select(p => p.Key))
    {
        Change(root => Row(root, section).Remove(key), $"missing {section}.{key}");
        Change(root => Row(root, section)[key] = null, $"null {section}.{key}");
    }
    foreach (var extra in new[] { "path", "command", "arguments", "replay", "input", "role", "token", "unknown" })
        Change(root => Row(root, section)[extra] = false, $"extra {section}.{extra}");
}
foreach (var field in new[] { "workspace", "deviceId", "epoch", "grantId" })
    Change(root => root[field] = Guid.Empty, "empty " + field);
foreach (var field in new[] { "control", "arrangement" })
{
    Change(root => root[field]![0] = null, "null row");
    Change(root => root[field]!.AsArray().Add(Row(root, field).DeepClone()), "duplicate row");
    Change(root => root[field]!.AsArray().Add(new JsonObject()), "missing row fields");
    foreach (var bad in new[] { " ", "*", "local", "LOCAL", "a/b", "a b", new string('a', 65) })
        Change(root => Row(root, field)["channel"] = bad, "bad channel");
    foreach (var bad in new[] { "", "*", "../slot", "slot --run", " x", "x ", new string('s', 161) })
        Change(root => Row(root, field)["slot"] = bad, "bad slot");
}
foreach (var bad in new[] { "week-7", "week-01", "DAILY", "2027-02-29", "2027-1-1", "2027-01-01\0", "*", "" })
    Change(root => Row(root, "arrangement")["scope"] = bad, "invalid calendar rule");
foreach (var bad in new string?[] { null, "FIRST", "first", "", "*", "a/../b", "a --run", new string('x', 161) })
    Change(root => Row(root, "arrangement")["taskIds"]![1] = bad, "invalid or ambiguous task");
Change(root => Row(root, "arrangement")["taskIds"] = new JsonArray(), "no tasks");
Change(root => Row(root, "arrangement")["move"] = false, "undo without edit");
Change(root => root["control"]![1]!["channel"] = "A", "case collision");
Change(root => Row(root, "control")["preflight"] = false, "start without preflight");
Change(root => root["control"]![1]!["preflight"] = false, "empty queue rights");
Change(root => Row(root, "control")["stop"] = 1, "integer right");
Change(root => Row(root, "control")["stop"] = "true", "text right");
Change(root => { root["control"] = new JsonArray(); root["arrangement"] = new JsonArray(); }, "no rights");
Change(root => root["version"] = 0, "old");
Change(root => root["version"] = 2, "unknown version");
Change(root => root["version"] = "1", "text version");
Change(root => root["Version"] = 1, "case mismatch");
foreach (var bad in new[] { "2027-01-01T10:15:00", "2027-01-02T10:15:00+01:00", "2027-01-01", "invalid" })
    Change(root => root["expiresAt"] = bad, "non-UTC time");
foreach (var bad in new[] { "", "{}", "[]", "null", "{", json[..^1], json + "{}", json.Insert(1, "\"version\":0,"),
    json.Replace("\"start\":true", "\"st\\u0061rt\":false,\"start\":true"),
    json.Replace("\"move\":true", "\"move\":false,\"move\":true"), json.Replace("first", "\\uD800") })
    Reject(Encoding.UTF8.GetBytes(bad), "bad JSON or duplicate field");
Reject(new byte[Protocol.MaxBytes + 1], "oversized");
var corrupt = bytes.ToArray();
corrupt[json.IndexOf("first", StringComparison.Ordinal)] = 0xff;
Reject(corrupt, "malformed UTF-8");

using var session = new CancellationTokenSource();
using var grant = new CancellationTokenSource();
ImmutableArray<string> visible = ["", "a", "b", "c"];
WebTaskAccessPolicy Policy(WebTaskAccess? current, ImmutableArray<string> channels) =>
    new(workspace, device, epoch, now.AddHours(1), channels, session.Token, current, grant.Token, clock);
var read = Policy(null, visible);
var policy = Policy(roundTrip, visible);
Check(read.CanRead("") && read.CanRead("c") && !read.CanRead("C") && !read.CanRead(null!), "read scope");
Check(!read.CanControl(id, Preflight, "one", ["a"]) && !read.CanEdit(id, Move, "daily", "one", "a", ["first"]), "read only");
Check(!Policy(access, []).CanRead("") && !Policy(null, default).CanRead("a"), "no visibility");
foreach (var invalid in new[] { access with { Workspace = Guid.NewGuid() }, access with { DeviceId = Guid.NewGuid() },
    access with { Epoch = Guid.NewGuid() }, access with { GrantId = Guid.NewGuid() }, access with { ExpiresAt = now },
    access with { ExpiresAt = now.AddHours(2) }, access with { Version = 0 }, access with { Arrangement = default },
    access with { Control = [null!] } })
{
    var denied = Policy(invalid, visible);
    Check(denied.CanRead("a") && !denied.CanControl(id, Start, "one", ["a"]) &&
        !denied.CanEdit(id, Move, "daily", "one", "a", ["first"]), "mismatched grant must leave only W1");
}
Check(!Policy(access, ["a", "b"]).CanControl(id, Start, "one", ["a"]), "partial visibility rejects entire grant");
Check(!Policy(access, ["a", "A", "b", ""]).CanRead("a"), "ambiguous visibility");
Check(!new WebTaskAccessPolicy(workspace, device, epoch, now.AddHours(1), visible, default, access, grant.Token, clock)
    .CanRead("a"), "non-revocable session");
Check(!new WebTaskAccessPolicy(workspace, device, epoch, now.AddHours(1), visible, session.Token, access, default, clock)
    .CanControl(id, Start, "one", ["a"]), "non-revocable approval");
Check(policy.CanControl(id, Preflight, "one", ["a", "b", ""]), "every queue has preflight");
Check(policy.CanControl(id, Start, "one", ["a", ""]) && !policy.CanControl(id, Start, "one", ["a", "b"]), "atomic start");
Check(!policy.CanControl(id, Preflight, "one", ["a", "c"]), "visible is not preflight");
Check(!policy.CanControl(id, Start, "ONE", ["a"]) && !policy.CanControl(id, Start, "one", ["A"]), "ordinal");
Check(!policy.CanControl(id, Stop, "one", ["a"]) && policy.CanControl(id, Stop, "two", ["a"]) &&
    !policy.CanControl(id, Preflight, "two", ["a"]), "stop independent by slot");
Check(policy.CanControl(id, Stop, "one", [""]), "explicit local stop");
foreach (var channels in new ImmutableArray<string>[] { default, [], [null!], [" "], ["*"], ["local"], ["", "a"], ["", ""] })
    Check(!policy.CanControl(id, Stop, "one", channels), "single explicit stop only");
Check(!policy.CanControl(id, Start, "one", ["a", "a"]) && !policy.CanControl(id, Start, "one", []), "empty or repeated queue");
Check(!policy.CanControl(id, default, "one", ["a"]) && !policy.CanControl(id, (WebTaskControlAction)99, "one", ["a"]), "unknown control");
Check(policy.CanEdit(id, Move, "daily", "one", "a", ["first", "last"]) &&
    policy.CanEdit(id, UndoMove, "daily", "one", "a", ["first", "last"]), "move and undo");
Check(!policy.CanEdit(id, Toggle, "daily", "one", "a", ["first"]) &&
    !policy.CanEdit(id, UndoToggle, "daily", "one", "a", ["first"]), "undo requires original permission");
Check(policy.CanEdit(id, Toggle, "week-0", "one", "a", ["first"]) &&
    !policy.CanEdit(id, UndoToggle, "week-0", "one", "a", ["first"]), "toggle without undo");
Check(policy.CanEdit(id, UndoToggle, "2027-01-01", "one", "", ["first"]) &&
    !policy.CanEdit(id, Toggle, "2027-01-01", "one", "", ["first", "first"]), "single entry only");
Check(!policy.CanEdit(id, Move, "week-0", "one", "a", ["first"]) &&
    !policy.CanEdit(id, Move, "daily", "two", "a", ["first"]) &&
    !policy.CanEdit(id, Move, "daily", "one", "b", ["first"]), "no implicit scope");
foreach (var tasks in new ImmutableArray<string>[] { default, [], [null!], [""], ["FIRST"], ["first", "other", "last"] })
    Check(!policy.CanEdit(id, Move, "daily", "one", "a", tasks), "all affected tasks required");
Check(!policy.CanEdit(id, default, "daily", "one", "a", ["first"]), "unknown edit");
using var otherSession = new CancellationTokenSource();
var disconnected = new WebTaskAccessPolicy(workspace, device, epoch, now.AddHours(1), visible, otherSession.Token,
    access, grant.Token, clock);
otherSession.Cancel();
Check(!disconnected.CanRead("a") && !disconnected.CanControl(id, Start, "one", ["a"]) &&
    !disconnected.CanEdit(id, Move, "daily", "one", "a", ["first"]), "pairing revoked while grant still live");
clock.Now = access.ExpiresAt;
Check(!policy.CanControl(id, Start, "one", ["a"]) && policy.CanRead("a"), "lease expired, read survives");
clock.Now = now.AddHours(1);
Check(!policy.CanRead("a"), "session expired");
clock.Now = now;
grant.Cancel();
Check(policy.CanRead("a") && !policy.CanControl(id, Stop, "two", ["a"]) &&
    !policy.CanEdit(id, UndoMove, "daily", "one", "a", ["first"]), "approval revoked, read survives");
session.Cancel();
Check(!read.CanRead("a") && !policy.CanRead(""), "pairing revoked");
Console.WriteLine($"WebTaskAccessChecks: {checks} passed");

sealed class TestClock(DateTimeOffset initial) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = initial;
    public override DateTimeOffset GetUtcNow() => Now;
}
