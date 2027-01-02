using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record ScriptAdaptationPackage(LaunchPresetLibrary Library, string PayloadHash)
{
    internal const int MaxBytes = 1024 * 1024;
    internal const string AssetName = "script-adaptations.json";
    internal const string ReleaseTag = "script-adaptations-v1";
    internal const string SignatureContext = "Yomori script adaptation payload v1\n";

    private static readonly JsonSerializerOptions Options = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly Regex IdPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z", RegexOptions.NonBacktracking);
    private static readonly Regex RepositoryPattern = new(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.NonBacktracking);
    private static readonly Regex DeviceName = new(@"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Relay only the verified envelope. A cache file might have changed after activation.
    internal ReadOnlyMemory<byte> Envelope { get; private init; }

    internal static byte[] ReadPublicKey(Assembly assembly)
    {
        try
        {
            var base64 = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(attribute => attribute.Key == "YomoriAdaptationPublicKey")?.Value;
            if (string.IsNullOrEmpty(base64)) return Array.Empty<byte>();
            var bytes = Convert.FromBase64String(base64);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out var length);
            if (length != bytes.Length || key.KeySize != 256) throw new CryptographicException("适配公钥格式无效。");
            return bytes;
        }
        catch (Exception error) when (error is CryptographicException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            FailureLog.Write("script-adaptation.read-public-key", error);
            return Array.Empty<byte>();
        }
    }

    internal static ScriptAdaptationPackage Read(ReadOnlyMemory<byte> bytes, byte[] publicKey, Version appVersion,
        LaunchPresetLibrary baseline)
    {
        Require(bytes.Length is > 0 and <= MaxBytes, "适配包大小无效。");
        using var envelope = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 24 });
        var payload = VerifyPayload(envelope.RootElement, publicKey, SignatureContext);
        ValidateJson(payload);
        var library = payload.Deserialize<LaunchPresetLibrary>(Options) ?? throw new InvalidDataException("适配包没有项目数据。");
        var version = new Version(appVersion.Major, appVersion.Minor, Math.Max(0, appVersion.Build));
        Require(library.Schema == 1 && library.Rev > 0 && library.Rev >= baseline.Rev && Version.TryParse(library.MinAppVersion, out var minimum)
            && minimum <= version, "适配包版本与当前程序不兼容。");
        ValidateLibrary(library, baseline);
        return new ScriptAdaptationPackage(library, HashPayload(payload)) { Envelope = bytes };
    }

    internal static string HashPayload(JsonElement payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload.GetRawText())));

    internal static JsonElement VerifyPayload(JsonElement root, byte[] publicKey, string context)
    {
        Require(root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 3,
            "适配包外层结构无效。");
        var keyId = Convert.ToHexString(SHA256.HashData(publicKey))[..16].ToLowerInvariant();
        if (root.GetProperty("keyId").GetString() != keyId) throw new CryptographicException("适配包签名密钥不匹配。");
        byte[] signature;
        try { signature = Convert.FromBase64String(root.GetProperty("signature").GetString() ?? ""); }
        catch (FormatException error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.script-adaptation-pack.verify-payload.0d608b1c", handledRoute: true);
            throw new CryptographicException("适配包签名格式无效。", error);
        }
        var payload = root.GetProperty("payload");
        Require(payload.ValueKind == JsonValueKind.Object, "适配包数据结构无效。");

        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out var consumed);
        if (consumed != publicKey.Length || key.KeySize != 256) throw new CryptographicException("适配公钥无效。");
        var signed = Encoding.UTF8.GetBytes(context + payload.GetRawText());
        if (!key.VerifyData(signed, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException("适配包签名校验失败。");

        return payload;
    }

    private static void ValidateJson(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    Require(names.Add(property.Name), $"适配包字段重复：{property.Name}。");
                    ValidateJson(property.Value);
                }
                break;
            case JsonValueKind.Array:
                Require(element.GetArrayLength() <= 512, "适配包数组过长。");
                foreach (var item in element.EnumerateArray()) ValidateJson(item);
                break;
            case JsonValueKind.String:
                var value = element.GetString()!;
                Require(value.Length <= 2048 && !value.Any(char.IsControl), "适配包文本含控制字符或超出长度。");
                break;
            case JsonValueKind.Null:
                throw new InvalidDataException("适配包包含空字段，请省略可选字段。");
        }
    }

    private static void ValidateLibrary(LaunchPresetLibrary library, LaunchPresetLibrary baseline)
    {
        var frontends = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var frontend in library.Frontends)
        {
            Require(IdPattern.IsMatch(frontend.Id) && frontends.Add(frontend.Id), $"公共前端 ID 无效：{frontend.Id}。");
            ValidatePresets(frontend.Entries, frontend.Commands, frontend.Log, frontend.Cleanup);
        }

        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Require(library.Projects.Count > 0, "适配包没有脚本项目。");
        foreach (var project in library.Projects)
        {
            Require(IdPattern.IsMatch(project.Id) && projects.Add(project.Id), $"项目 ID 无效：{project.Id}。");
            Require(project.Entries.Count > 0 && !string.IsNullOrWhiteSpace(project.Name) && !string.IsNullOrWhiteSpace(project.Game)
                && Uri.TryCreate(project.Source, UriKind.Absolute, out var source) && source.Scheme == Uri.UriSchemeHttps
                && source.UserInfo.Length == 0, $"项目名称、启动文件或来源无效：{project.Id}。");
            Require(project.Frontend.Length == 0 || frontends.Contains(project.Frontend), $"未知前端：{project.Frontend}。");
            Require(project.MirrorChyanRid.Length == 0 || IdPattern.IsMatch(project.MirrorChyanRid), "Mirror 酱项目 ID 无效。");
            ValidatePresets(project.Entries, project.Commands, project.Log, project.Cleanup);
            if (project.Download is { } download)
            {
                Require(RepositoryPattern.IsMatch(download.Repository) && !download.Repository.Split('/').Any(part => part is "." or ".."),
                    $"上游仓库无效：{project.Id}。");
                Require(download.AssetPatterns.Count <= 16, "下载资产模式过多。");
                foreach (var pattern in download.AssetPatterns)
                {
                    ValidateFileName(pattern, glob: true);
                    Require(Path.GetExtension(pattern).ToLowerInvariant() is ".zip" or ".7z" or ".exe", "下载资产扩展名无效。");
                }
            }

            Require(project.LogRules.Count <= 24, "项目日志展示规则过多。");
            foreach (var rule in project.LogRules)
            {
                ValidateFileName(rule.FilePattern, glob: true);
                rule.Compile();
            }
        }

        Require(baseline.Projects.All(project => projects.Contains(project.Id)), "适配包缺少客户端已有的脚本项目 ID。");
        foreach (var entry in library.LogsByEntry)
        {
            foreach (var name in entry.Entries) ValidateFileName(name);
            ValidateLog(entry.Log ?? throw new InvalidDataException("入口日志预设为空。"));
        }
    }

    private static void ValidatePresets(List<string> entries, List<LaunchCommand> commands, LaunchLogPreset? log,
        LaunchCleanup? cleanup)
    {
        foreach (var entry in entries) ValidateFileName(entry);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Require(commands.Count <= 64, "脚本启动预设过多。");
        foreach (var command in commands)
        {
            Require(IdPattern.IsMatch(command.Id) && ids.Add(command.Id) && !string.IsNullOrWhiteSpace(command.Name),
                $"启动预设 ID 或名称无效：{command.Id}。");
            Require(!CommandLine.LooksLikeFullCommand(command.Args) && command.Args.IndexOfAny("&|<>^%!".ToCharArray()) < 0,
                $"启动预设只允许填写已选脚本的参数：{command.Id}。");
            Require(command.TimeoutMinutes is >= 0 and <= 1440, "启动预设超时时间无效。");
            if (command.RequiresFile.Length > 0) ValidateRelative(command.RequiresFile);
            if (command.Monitor is { } monitor)
            {
                Require(monitor.Kind is "direct" or "process" or "window", "启动预设的监控类型无效。");
                Require(monitor.WindowProcessKeyword.Length == 0 ||
                    (monitor.Kind == "window" && monitor.WindowProcessKeyword == "ok" && monitor.Keywords.Count == 0),
                    "OK 脚本主窗口监控使用独立的进程关键词。");
            }
        }

        if (log is not null) ValidateLog(log);
        if (cleanup is not null)
            foreach (var name in cleanup.Launcher.Concat(cleanup.Main).Concat(cleanup.Game)) ValidateFileName(name);
    }

    private static void ValidateLog(LaunchLogPreset log)
    {
        foreach (var dir in log.Dirs) ValidateRelative(dir);
        foreach (var pattern in log.Pattern.Split(';')) ValidateFileName(pattern.Trim(), glob: true);
        Require(log.Encoding is "auto" or "utf8" or "gbk", "日志编码选项无效。");
    }

    private static void ValidateRelative(string path)
    {
        Require(path.Length <= 512, "适配包路径过长。");
        foreach (var part in path.Split('\\', '/')) ValidateFileName(part);
    }

    private static void ValidateFileName(string name, bool glob = false)
    {
        var invalid = glob ? "\\/:<>|\"" : "\\/:<>|\"?*";
        Require(!string.IsNullOrWhiteSpace(name) && name.Length <= 255 && name.IndexOfAny(invalid.ToCharArray()) < 0
            && !name.EndsWith('.') && !name.EndsWith(' ') && !DeviceName.IsMatch(name), $"无效文件名：{name}。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
