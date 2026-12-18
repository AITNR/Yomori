using System;
using System.Linq;
using System.Text;

namespace Yomori.Models;

// Also compiled into the isolated Windows UIA worker. Keep this protocol compatible with .NET Framework.
public sealed class KeywordFallbackRule
{
    public const int CurrentVersion = 1;
    public int Version { get; set; }
    public string Key { get; set; } = "";
    public string ImagePath { get; set; } = "";
    public string ImageSha256 { get; set; } = "";
    public string WindowClass { get; set; } = "";
    public string WindowName { get; set; } = "";
    public KeywordFallbackNode? Button { get; set; }
    public KeywordFallbackNode? Idle { get; set; }
    public KeywordFallbackNode? Running { get; set; }

    public KeywordFallbackRule Clone() => new()
    {
        Version = Version, Key = Key, ImagePath = ImagePath, ImageSha256 = ImageSha256,
        WindowClass = WindowClass, WindowName = WindowName, Button = Button?.Clone(),
        Idle = Idle?.Clone(), Running = Running?.Clone(),
    };

    public bool IsComplete() => Version == CurrentVersion && Guid.TryParseExact(Key, "N", out _)
        && !string.IsNullOrWhiteSpace(ImagePath) && ImageSha256?.Length == 64
        && ImageSha256.All(Uri.IsHexDigit) && !string.IsNullOrWhiteSpace(WindowClass)
        && MatchesButton(Button) && IsMarker(Idle) && IsMarker(Running)
        && !SamePath(Button, Idle) && !SamePath(Button, Running) && !SamePath(Idle, Running);

    public static bool IsMarker(KeywordFallbackNode? node) => node != null && node.Visible
        && node.HasStablePath() && node.Type == "Text" && !string.IsNullOrWhiteSpace(node.Name);
    public static bool MatchesButton(KeywordFallbackNode? node) => node != null && node.Visible && node.Enabled
        && node.Invokable && node.Type == "Button" && node.HasStablePath() && KeywordRank(node.Name) > 0;

    // Do not match substrings: e.g. "未开始", "开始游戏", "停止执行" and "打开任务页" are not starts.
    public static int KeywordRank(string? name)
    {
        if (name is null || string.IsNullOrWhiteSpace(name) || name.Length > 100) return 0;
        var clean = new string(name.Normalize(NormalizationForm.FormKC)
            .Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)).ToArray()).ToLowerInvariant();
        return clean switch
        {
            "启动任务" or "执行任务" or "开始执行任务" or "开始执行" or "starttask" or "runtask" => 2,
            "开始" or "执行" or "启动" or "start" or "run" => 1,
            _ => 0,
        };
    }

    public static bool SamePath(KeywordFallbackNode? a, KeywordFallbackNode? b) => a?.Path != null && b?.Path != null
        && a.Path.Length == b.Path.Length && a.Path.Zip(b.Path, (x, y) => x != null && y != null &&
             string.Equals(x.Type, y.Type, StringComparison.Ordinal) &&
             string.Equals(x.Id, y.Id, StringComparison.Ordinal) &&
             string.Equals(x.Name, y.Name, StringComparison.Ordinal) &&
             string.Equals(x.Class, y.Class, StringComparison.Ordinal)).All(equal => equal);
}

public sealed class KeywordFallbackNode
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public bool Visible { get; set; }
    public bool Enabled { get; set; }
    public bool Invokable { get; set; }
    public KeywordFallbackPart[] Path { get; set; } = Array.Empty<KeywordFallbackPart>();
    public KeywordFallbackNode Clone() => new()
    {
        Name = Name, Type = Type, Visible = Visible, Enabled = Enabled, Invokable = Invokable,
        Path = Path?.Select(p => p == null ? new KeywordFallbackPart() :
            new KeywordFallbackPart { Type = p.Type, Id = p.Id, Name = p.Name, Class = p.Class }).ToArray()
            ?? Array.Empty<KeywordFallbackPart>(),
    };
    public bool HasStablePath() => Path?.Length > 0 && Path.Length <= 24 &&
        Path.All(x => x != null && x.Type?.Length > 0 && x.Type.Length <= 64
            && x.Id?.Length <= 1024 && x.Name?.Length <= 160 && x.Class?.Length <= 256)
        && !string.IsNullOrEmpty(Path[Path.Length - 1].Id)
        && Type == Path[Path.Length - 1].Type && Name == Path[Path.Length - 1].Name;
}

public sealed class KeywordFallbackPart
{
    public string Type { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Class { get; set; } = "";
}

public sealed class KeywordFallbackRequest
{
    public string ImagePath { get; set; } = "";
    public int OwnerPid { get; set; }
    public int TargetPid { get; set; }
    public long TargetStarted { get; set; }
    public KeywordFallbackRule? Rule { get; set; }
    public string Id { get; set; } = "";
    public string AttemptPath { get; set; } = "";
    public string CancelPath { get; set; } = "";
}

public sealed class KeywordFallbackResult
{
    public string Code { get; set; } = "";
    public string Diagnostic { get; set; } = "";
    public string Id { get; set; } = "";
    public string ImageSha256 { get; set; } = "";
    public string WindowClass { get; set; } = "";
    public string WindowName { get; set; } = "";
    public bool LimitedTarget { get; set; }
    public KeywordFallbackNode[] Buttons { get; set; } = Array.Empty<KeywordFallbackNode>();
    public KeywordFallbackNode[] Markers { get; set; } = Array.Empty<KeywordFallbackNode>();
}

// Pure, shared decision used by the genuine Windows UIA worker and the automated tests.
public static class KeywordFallbackMatch
{
    public static int Unique(KeywordFallbackNode wanted, KeywordFallbackNode[] observed)
    {
        var index = -1;
        for (var i = 0; i < observed.Length; i++)
        {
            if (!KeywordFallbackRule.SamePath(wanted, observed[i])) continue;
            if (index >= 0) return -2;
            index = i;
        }
        return index;
    }

    public static string Initial(KeywordFallbackRule rule, KeywordFallbackNode[] observed, out int button)
    {
        button = -1;
        if (!rule.IsComplete()) return "invalid-rule";
        var idle = Unique(rule.Idle!, observed);
        var running = Unique(rule.Running!, observed);
        if (running == -2 || idle == -2) return "ambiguous-state";
        if (running >= 0 && KeywordFallbackRule.IsMarker(observed[running]))
            return idle >= 0 && KeywordFallbackRule.IsMarker(observed[idle]) ? "ambiguous-state" : "already-running";
        if (idle < 0 || !KeywordFallbackRule.IsMarker(observed[idle])) return "not-idle";
        button = Unique(rule.Button!, observed);
        if (button < 0 || !KeywordFallbackRule.MatchesButton(observed[button])) return "button-unavailable";
        return "ready";
    }

    public static bool Started(KeywordFallbackRule rule, KeywordFallbackNode[] observed)
    {
        var idle = Unique(rule.Idle!, observed);
        var running = Unique(rule.Running!, observed);
        return idle != -2 && running >= 0 && KeywordFallbackRule.IsMarker(observed[running])
            && (idle == -1 || !KeywordFallbackRule.IsMarker(observed[idle]));
    }
}

