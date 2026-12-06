// -*- coding: utf-8 -*-
using System;

namespace Yomori.Models;

/// <summary>解析和比较代理报告的版本号。</summary>
public static class AgentVersionInfo
{
    /// <summary>两个版本号是不是同一个版本。<b>任一侧读不出来就判「不同」</b>。</summary>
    /// <remarks>
    /// 判「不同」而不是「相同」，是因为调用方用它决定「要不要替换代理」：
    /// 读不出来时宁可多替换一次，也不要静默保留一个来路不明的旧代理。
    /// </remarks>
    public static bool Same(string? left, string? right)
    {
        var a = Parse(left);
        var b = Parse(right);
        if (a is null || b is null)
        {
            return false;
        }

        for (var i = 0; i < 4; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// <paramref name="version"/> 是否 ≥ <paramref name="minimum"/>。
    ///
    /// <para><b>任一读不出来就返回 false</b>：调用方用它决定"这个代理能不能认新字段"，
    /// 判不清时宁可走保守分支（拒绝下发 + 提示重部署），也不要让旧代理把等待/收尾任务
    /// 当成"脚本路径为空"标异常 —— 那种错误看起来像配置坏了，实际是版本不匹配。</para>
    /// </summary>
    public static bool IsAtLeast(string? version, string minimum)
    {
        var a = Parse(version);
        var b = Parse(minimum);
        if (a is null || b is null)
        {
            return false;
        }

        for (var i = 0; i < 4; i++)
        {
            if (a[i] != b[i])
            {
                return a[i] > b[i];
            }
        }

        return true;
    }

    /// <summary>解析成四段数字（缺位补 0）；完全不像版本号时返回 <c>null</c>。</summary>
    private static int[]? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (trimmed.Length == 0 || !char.IsDigit(trimmed[0]))
        {
            return null;
        }

        var parts = new int[4];
        var index = 0;
        foreach (var segment in trimmed.Split('.'))
        {
            if (index >= 4)
            {
                break;
            }

            // 只取前导数字：'0-rc1' 视作 0，'184' 视作 184
            var digits = 0;
            while (digits < segment.Length && char.IsDigit(segment[digits]))
            {
                digits++;
            }

            parts[index++] = digits == 0
                ? 0
                : ParsePart(segment, digits);
        }

        return parts;
    }

    /// <summary>把一段前导数字转成 int；超过 9 位时只取前 9 位（版本号用不到那么长，防溢出）。</summary>
    private static int ParsePart(string segment, int digits)
    {
        var length = Math.Min(digits, 9);
        return int.TryParse(segment.AsSpan(0, length), out var value) ? value : 0;
    }
}
