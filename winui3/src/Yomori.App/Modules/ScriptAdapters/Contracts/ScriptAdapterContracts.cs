using System;
using System.Collections.Generic;
using Yomori.Models;

namespace Yomori.Modules.ScriptAdapters.Contracts;

/// <summary>供内置适配描述匹配的只读上下文。OtherHints 保留入口之外的旧线索，首批用它承载日志模式。</summary>
public sealed record MatchInput(
    string? PresetId,
    string? Entry,
    string? LogPath,
    IReadOnlyList<string> OtherHints);

/// <summary>一个保持旧优先级的匹配规则。</summary>
public sealed record MatchRule(
    string RuleId,
    int LegacyOrder,
    Func<MatchInput, bool> Accept);

/// <summary>内置适配器的不可变描述。Create 每次都必须返回独立的有状态实例。</summary>
public sealed record AdapterDescriptor(
    string AdapterId,
    IReadOnlyList<MatchRule> Rules,
    Func<IExternalLogAdapter> Create,
    Func<IReadOnlyList<string>, bool>? Probe);

/// <summary>匹配结果只携带选择依据，不携带适配器实例或运行状态。</summary>
public sealed record Selection(
    string AdapterId,
    string RuleId,
    int Order);
