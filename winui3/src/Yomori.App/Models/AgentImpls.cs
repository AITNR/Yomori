// -*- coding: utf-8 -*-
using System;

namespace Yomori.Models;

/// <summary>
/// 会话代理的两套实现。配置里存字符串（<c>config.json</c> 的 <c>agent_impl</c>），
/// 不用枚举 —— 与 <c>ClientModes</c> / <c>SessionFinishModes</c> 的既有写法一致，
/// 手改配置写错时也只会退成默认值，不会让整份配置反序列化失败。
///
/// <para>为什么并存一个版本周期（决策 1）：Rust 版是新写的三千行，第一次上车不能
/// 直接把老实现摘掉。出问题时把 <c>agent_impl</c> 改回 <c>dotnet</c> 重新部署即可回到
/// 已验证的老路径，不需要回滚整个版本。</para>
/// </summary>
public static class AgentImpls
{
    /// <summary>.NET 8 自包含代理（<c>src/Yomori.Agent</c>），2.x 时代一直在用的那份。</summary>
    public const string DotNet = "dotnet";

    /// <summary>Rust 代理（<c>agent-rs</c>，3.0.0 起）。单文件、静态 CRT。</summary>
    public const string Rust = "rust";

    /// <summary>
    /// 默认实现。<b>P8 之前固定为 <see cref="DotNet"/></b>：Rust 版还没跑真机矩阵，
    /// 翻默认必须在真机验证通过之后再做（计划书 §7.2 第 5 步）。
    /// </summary>
    public const string Default = DotNet;

    /// <summary>
    /// 归一化：只认 <c>rust</c>（大小写不敏感），其余一切（空、拼错、旧值）都算 .NET。
    ///
    /// <para>刻意不抛错也不留空：这个值决定"部署哪一份载荷"，留空会让部署走到
    /// "两个目录都找不到"的岔路上，报出来的错与真实原因无关。</para>
    /// </summary>
    public static string Normalize(string? value) =>
        string.Equals((value ?? string.Empty).Trim(), Rust, StringComparison.OrdinalIgnoreCase)
            ? Rust
            : DotNet;

    public static bool IsRust(string? value) => string.Equals(Normalize(value), Rust, StringComparison.Ordinal);

    /// <summary>给人看的名字（日志、部署结果、状态行）。</summary>
    public static string Display(string? value) => IsRust(value) ? "Rust" : ".NET";

    /// <summary>
    /// 随包载荷目录名（安装目录下的子目录）。两套实现各占一个，
    /// <b>不能共用一个目录</b> —— 两个 exe 同名同路径，打包时后一个会把前一个覆盖掉。
    /// </summary>
    public static string ShippedDirName(string? value) => IsRust(value) ? "agent-rust" : "agent";
}
