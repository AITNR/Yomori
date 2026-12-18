using System.Text.Json;
using Yomori.Models;

var checks = 0;
void Check(bool condition, string context)
{
    if (!condition) throw new Exception(context);
    checks++;
}

KeywordFallbackNode Node(string name, string id, string type, bool active = true, bool visible = true,
    bool invoke = false, string panel = "Tasks")
    => new()
    {
        Name = name, Type = type, Visible = visible, Enabled = active, Invokable = invoke,
        Path = new[] { new KeywordFallbackPart { Id = panel, Type = "Group", Name = panel },
            new KeywordFallbackPart { Id = id, Name = name, Type = type } },
    };

var start = Node("开始", "open", "Button", invoke: true);
var idle = Node("待执行", "idle", "Text");
var running = Node("执行中", "running", "Text");
var rule = new KeywordFallbackRule
{
    Version = 1, Key = Guid.NewGuid().ToString("N"), ImagePath = @"C:\Test\Fixture.exe",
    ImageSha256 = new string('A', 64), WindowClass = "Fixture", Button = start, Idle = idle, Running = running,
};
string First(params KeywordFallbackNode[] nodes) => KeywordFallbackMatch.Initial(rule, nodes, out _);
bool Started(params KeywordFallbackNode[] nodes) => KeywordFallbackMatch.Started(rule, nodes);

foreach (var keyword in new[] { "开始", "执行", "启动", "Start", "RUN" })
    Check(KeywordFallbackRule.KeywordRank(keyword) == 1, $"weak {keyword}");
foreach (var keyword in new[] { "执行任务", "启动任务", "开始执行任务", "开始 执行", "Start Task", "Run Task" })
    Check(KeywordFallbackRule.KeywordRank(keyword) == 2, $"strong {keyword}");
foreach (var keyword in new[] { "未开始", "开始游戏", "停止执行", "取消", "任务", "Start Game", "执行失败", "重新执行任务" })
    Check(KeywordFallbackRule.KeywordRank(keyword) == 0, $"negative {keyword}");

Check(rule.IsComplete(), "valid configured rule");
Check(!new KeywordFallbackRule().IsComplete(), "legacy or new empty config");
Check(JsonSerializer.Deserialize<KeywordFallbackRule>(JsonSerializer.Serialize(rule))!.IsComplete(), "normal serialization");
var copy = rule.Clone();
copy.Button!.Path[0].Id = "changed";
Check(rule.Button!.Path[0].Id != copy.Button.Path[0].Id, "snapshot must not share mutable selector");
Check(!KeywordFallbackRule.MatchesButton(Node("开始游戏", "start-game", "Button", invoke: true)), "navigation excluded");
Check(!KeywordFallbackRule.MatchesButton(Node("开始", "", "Button", invoke: true)), "missing stable ID excluded");
Check(First(start, idle) == "ready", "only validated control and idle");
Check(First(start, start.Clone(), idle) == "button-unavailable", "duplicate exact path blocked");
Check(First(Node("开始", "open", "Button", invoke: true, panel: "Other"), idle) == "button-unavailable", "same id elsewhere blocked");
Check(First(Node("开始", "open", "Button", active: false, invoke: true), idle) == "button-unavailable", "disabled blocked");
Check(First(Node("开始", "open", "Button", visible: false, invoke: true), idle) == "button-unavailable", "hidden blocked");
Check(First(Node("开始", "open", "Button"), idle) == "button-unavailable", "missing Invoke blocked");
Check(First(start) == "not-idle", "only start label is not proof");
Check(First(start, running) == "already-running", "already running is not a second invoke");
Check(First(start, idle, running) == "ambiguous-state", "contradictory states blocked");
Check(First(start, idle, running, running.Clone()) == "ambiguous-state", "duplicated running marker blocked");
Check(First(start, idle, idle.Clone()) == "ambiguous-state", "duplicated idle marker blocked");
Check(First(start, idle, Node("执行中", "running", "Text", visible: false)) == "ready", "hidden running text not positive proof");
Check(Started(running), "after trigger, unique running + idle absent");
Check(!Started(idle, running), "idle still present means unconfirmed");
Check(!Started(), "page transition alone is not started");
Check(!Started(running, running.Clone()), "ambiguous running never succeeds");
Check(!Started(idle), "timeout/no state change never succeeds");

Console.WriteLine($"Keyword fallback policy: {checks} checks passed.");

