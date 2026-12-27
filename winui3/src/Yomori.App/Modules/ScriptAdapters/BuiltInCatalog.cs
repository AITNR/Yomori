using System;
using System.Collections.Generic;
using Yomori.Models;
using Yomori.Modules.ScriptAdapters.BuiltIns.BetterGI;
using Yomori.Modules.ScriptAdapters.BuiltIns.MaaBbb;
using Yomori.Modules.ScriptAdapters.BuiltIns.MaaEnd;
using Yomori.Modules.ScriptAdapters.BuiltIns.March7th;
using Yomori.Modules.ScriptAdapters.Contracts;

namespace Yomori.Modules.ScriptAdapters;

/// <summary>
/// 内置脚本适配描述的显式目录。
///
/// <para>目录只做不可变描述的选择和工厂转发，不保存任何一次日志流的状态。
/// 新增内置族时在这里登记一项，匹配顺序仍由每个描述的 LegacyOrder 决定。</para>
/// </summary>
public sealed class BuiltInCatalog
{
    private const string ContentProbeRuleId = "content-probe";
    private const int ContentProbeOrder = int.MaxValue;

    private readonly IReadOnlyList<AdapterDescriptor> _descriptors;
    private readonly IReadOnlyList<(AdapterDescriptor Descriptor, MatchRule Rule)> _orderedRules;

    public static BuiltInCatalog Default { get; } = new(new[]
    {
        March7thAdapterDescriptor.Description,
        BetterGIAdapterDescriptor.Description,
        MaaEndAdapterDescriptor.Description,
        MaaBbbAdapterDescriptor.Description,
    });

    public BuiltInCatalog(IEnumerable<AdapterDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        var source = new List<AdapterDescriptor>();
        foreach (var descriptor in descriptors)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            source.Add(descriptor);
        }

        Validate(source);
        _descriptors = Freeze(source);

        var rules = new List<(AdapterDescriptor Descriptor, MatchRule Rule)>();
        foreach (var descriptor in _descriptors)
        {
            foreach (var rule in descriptor.Rules) rules.Add((descriptor, rule));
        }
        rules.Sort(static (left, right) => left.Rule.LegacyOrder.CompareTo(right.Rule.LegacyOrder));
        _orderedRules = Array.AsReadOnly(rules.ToArray());
    }

    public IReadOnlyList<AdapterDescriptor> Descriptions => _descriptors;

    /// <summary>实例选择路径。规则按全目录 LegacyOrder 的实际旧顺序执行。</summary>
    public bool Select(MatchInput input, out Selection selection)
    {
        ArgumentNullException.ThrowIfNull(input);
        foreach (var (descriptor, rule) in _orderedRules)
        {
            if (!rule.Accept(input)) continue;
            selection = new Selection(descriptor.AdapterId, rule.RuleId, rule.LegacyOrder);
            return true;
        }

        selection = null!;
        return false;
    }

    /// <summary>实例工厂路径。每次调用都创建新的有状态适配器。</summary>
    public bool Create(Selection selection, out IExternalLogAdapter? adapter)
    {
        ArgumentNullException.ThrowIfNull(selection);
        foreach (var descriptor in _descriptors)
        {
            if (!string.Equals(descriptor.AdapterId, selection.AdapterId, StringComparison.Ordinal)) continue;

            if (string.Equals(selection.RuleId, ContentProbeRuleId, StringComparison.Ordinal))
            {
                if (selection.Order != ContentProbeOrder || descriptor.Probe is null)
                {
                    adapter = null;
                    return false;
                }
            }
            else
            {
                var registered = false;
                foreach (var rule in descriptor.Rules)
                {
                    if (!string.Equals(rule.RuleId, selection.RuleId, StringComparison.Ordinal) ||
                        rule.LegacyOrder != selection.Order) continue;
                    registered = true;
                    break;
                }

                if (!registered)
                {
                    adapter = null;
                    return false;
                }
            }

            var instance = descriptor.Create();
            if (instance is null || !string.Equals(instance.Id, descriptor.AdapterId, StringComparison.Ordinal))
            {
                adapter = null;
                return false;
            }

            adapter = instance;
            return true;
        }

        adapter = null;
        return false;
    }

    /// <summary>实例内容探测路径。探针返回选择依据，适配器仍经同一工厂创建。</summary>
    public bool Probe(IReadOnlyList<string> lines, out Selection selection)
    {
        ArgumentNullException.ThrowIfNull(lines);
        foreach (var descriptor in _descriptors)
        {
            if (descriptor.Probe?.Invoke(lines) != true) continue;
            selection = new Selection(descriptor.AdapterId, "content-probe", int.MaxValue);
            return true;
        }

        selection = null!;
        return false;
    }

    private static IReadOnlyList<AdapterDescriptor> Freeze(IReadOnlyList<AdapterDescriptor> descriptors)
    {
        var frozen = new List<AdapterDescriptor>(descriptors.Count);
        foreach (var descriptor in descriptors)
        {
            var rules = new List<MatchRule>(descriptor.Rules);
            frozen.Add(descriptor with { Rules = Array.AsReadOnly(rules.ToArray()) });
        }

        return Array.AsReadOnly(frozen.ToArray());
    }

    private static void Validate(IReadOnlyList<AdapterDescriptor> descriptors)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var orders = new HashSet<int>();
        foreach (var descriptor in descriptors)
        {
            if (string.IsNullOrWhiteSpace(descriptor.AdapterId))
                throw new InvalidOperationException("内置适配描述缺少 AdapterId。");
            if (!ids.Add(descriptor.AdapterId))
                throw new InvalidOperationException($"重复的内置适配器 ID：{descriptor.AdapterId}");
            if (descriptor.Rules is null || descriptor.Rules.Count == 0)
                throw new InvalidOperationException($"内置适配器没有匹配规则：{descriptor.AdapterId}");
            if (descriptor.Create is null)
                throw new InvalidOperationException($"内置适配器没有工厂：{descriptor.AdapterId}");

            foreach (var rule in descriptor.Rules)
            {
                if (rule is null || string.IsNullOrWhiteSpace(rule.RuleId) || rule.Accept is null)
                    throw new InvalidOperationException($"内置适配器存在无效规则：{descriptor.AdapterId}");
                if (string.Equals(rule.RuleId, ContentProbeRuleId, StringComparison.Ordinal) ||
                    rule.LegacyOrder == ContentProbeOrder)
                    throw new InvalidOperationException($"内置适配器规则占用内容探测保留组合：{descriptor.AdapterId}/{rule.RuleId}/{rule.LegacyOrder}");
                if (!orders.Add(rule.LegacyOrder))
                    throw new InvalidOperationException($"重复的内置规则序号：{rule.LegacyOrder}");
            }
        }
    }
}
