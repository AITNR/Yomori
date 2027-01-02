using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace Yomori.Services;

/// <summary>
/// 判断「已部署的代理副本」与「本次要铺的载荷」是不是同一份构建。
///
/// <para>为什么不能用 exe 的时间戳：主控端那一份副本的 manifest 会被 mt.exe 就地改写
/// （全量副本时代），改写后的时间戳只说明"什么时候改过"，不说明是哪个版本。</para>
///
/// <para>所以比的是**业务程序集本身**：<c>&lt;主名&gt;.dll</c> + <c>.deps.json</c> +
/// <c>.runtimeconfig.json</c> 三件套逐字节一致。主名从 exe 文件名派生，
/// 因为现在有两种载荷 —— 精简代理 <c>Yomori.Agent.exe</c>（Yomori.Agent.dll）
/// 与全量副本 <c>Yomori.exe</c>（Yomori.dll）—— 写死名字会让其中一种永远判不等，
/// 结果每次部署都全量重铺一遍。</para>
///
/// <para>【Rust 载荷（P7）】<c>agent-rust\</c> 里只有一个 exe：静态 CRT、没有托管程序集，
/// 上述三件套根本不存在。所以「源目录有没有 <c>&lt;主名&gt;.dll</c>」就是两种载荷的天然分界，
/// 判据自动切换成**整文件 SHA-256**，不需要调用方再传一个"是不是单文件"的开关
/// （传开关就有漏传的可能，漏传的表现是"每次都全量重铺"或"改了却不更新"）。</para>
/// </summary>
public static class AgentPayloadIdentity
{
    private static readonly string[] ReplayFiles = { "GuiReplay.ps1", "GuiLocatorMath.cs", "GuiTemplateMatch.cs" };

    internal static bool CompleteRustBundle(string exe)
    {
        try
        {
            var dir = Path.GetDirectoryName(exe)!;
            var gui = Path.Combine(dir, "gui");
            static bool Plain(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
            static bool Valid(string path) => File.Exists(path) && Plain(path) && new FileInfo(path).Length > 0;
            if (!Directory.Exists(dir) || !Plain(dir) || !Directory.Exists(gui) || !Plain(gui) ||
                !Valid(exe) || File.Exists(Path.ChangeExtension(exe, ".dll"))) return false;
            foreach (var name in ReplayFiles)
                if (!Valid(Path.Combine(gui, name))) return false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("agent-payload.inspect-rust", error, level: FailureLog.Level.Warning);
            return false;
        }
    }

    public static bool Matches(string sourceExe, string targetExe, string? correlation = null)
    {
        try
        {
            if (!File.Exists(sourceExe) || !File.Exists(targetExe))
            {
                return false;
            }

            var sourceDir = Path.GetDirectoryName(sourceExe)!;
            var targetDir = Path.GetDirectoryName(targetExe)!;
            var stem = Path.GetFileNameWithoutExtension(sourceExe);

            // 回放脚本也属于程序载荷，不能仅凭 EXE 一致就跳过更新。
            foreach (var name in ReplayFiles)
            {
                var source = Path.Combine(sourceDir, "gui", name);
                if (File.Exists(source) && !SameFile(source, Path.Combine(targetDir, "gui", name))) return false;
            }

            if (!File.Exists(Path.Combine(sourceDir, stem + ".dll")))
            {
                return SameFile(sourceExe, targetExe);
            }

            var required = new List<string>
            {
                stem + ".dll",
                stem + ".deps.json",
                stem + ".runtimeconfig.json",
            };

            // PRI 只有带 XAML 的那一份才有（全量副本）。精简代理没有界面资源，
            // 它缺失是正常情况 —— 但**源里有就必须比**，否则"换了界面资源却没换代理"会被漏掉。
            if (File.Exists(Path.Combine(sourceDir, stem + ".pri")))
            {
                required.Add(stem + ".pri");
            }

            foreach (var name in required)
            {
                if (!SameFile(Path.Combine(sourceDir, name), Path.Combine(targetDir, name)))
                {
                    return false;
                }
            }

            return true;
        }
        catch (FileNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-payload-identity.matches.c6fd3264", handledRoute: true);
            return false;
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-payload-identity.matches.a0365216", handledRoute: true);
            return false;
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-payload.compare-identity", error, correlation, level: FailureLog.Level.Warning);
            return false;
        }
    }

    /// <summary>两个文件长度相同且 SHA-256 一致。任一不存在、读不出都算不一致。</summary>
    private static bool SameFile(string source, string target)
    {
        if (!File.Exists(source) || !File.Exists(target))
        {
            return false;
        }

        if (new FileInfo(source).Length != new FileInfo(target).Length)
        {
            return false;
        }

        using var a = File.OpenRead(source);
        using var b = File.OpenRead(target);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(a), SHA256.HashData(b));
    }
}
