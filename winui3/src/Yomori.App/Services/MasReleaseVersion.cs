using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Yomori.Services;

// Only projects the public versions already validated by PyPI into display channels.
// It does not interpret Requires-Dist, decide SDK compatibility, or authorize installation.
// See Python Packaging User Guide, "Version specifiers", public version ordering.
internal static class MasReleaseVersion
{
    private static readonly Regex PublicVersion = new(
        @"\Av?(?:(?<epoch>[0-9]+)!)?(?<release>[0-9]+(?:\.[0-9]+)*)(?:[-_.]?(?<pre>alpha|beta|preview|pre|rc|a|b|c)[-_.]?(?<preN>[0-9]*))?(?:-(?<implicitPost>[0-9]+)|[-_.]?(?<post>post|rev|r)[-_.]?(?<postN>[0-9]*))?(?<dev>[-_.]?dev[-_.]?[0-9]*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private sealed record OrderKey(BigInteger Epoch, BigInteger[] Release, int Pre, BigInteger PreNumber,
        BigInteger PostNumber, bool Dev) : IComparable<OrderKey>
    {
        public int CompareTo(OrderKey? other)
        {
            if (other is null) return 1;
            var compare = Epoch.CompareTo(other.Epoch);
            if (compare != 0) return compare;
            for (var i = 0; i < Math.Max(Release.Length, other.Release.Length); i++)
            {
                compare = (i < Release.Length ? Release[i] : BigInteger.Zero)
                    .CompareTo(i < other.Release.Length ? other.Release[i] : BigInteger.Zero);
                if (compare != 0) return compare;
            }
            compare = Pre.CompareTo(other.Pre);
            if (compare != 0) return compare;
            compare = PreNumber.CompareTo(other.PreNumber);
            return compare == 0 ? PostNumber.CompareTo(other.PostNumber) : compare;
        }
    }

    private static BigInteger Number(string value) =>
        value.Length == 0 ? BigInteger.Zero : BigInteger.Parse(value, CultureInfo.InvariantCulture);

    private static OrderKey? Parse(string value)
    {
        if (value.Length is 0 or > 80) return null;
        var match = PublicVersion.Match(value);
        if (!match.Success) return null;
        var g = match.Groups;
        var pre = g["pre"].Value.ToLowerInvariant() switch
        {
            "a" or "alpha" => 0,
            "b" or "beta" => 1,
            "" => 3,
            _ => 2,
        };
        var post = g["implicitPost"].Success ? Number(g["implicitPost"].Value) :
            g["post"].Success ? Number(g["postN"].Value) : -BigInteger.One;
        return new OrderKey(Number(g["epoch"].Value), g["release"].Value.Split('.').Select(Number).ToArray(),
            pre, Number(g["preN"].Value), post, g["dev"].Success);
    }

    internal static string Channel(string value) => Parse(value) switch
    {
        { Dev: true } => "dev", { Pre: 3 } => "stable", not null => "preview", _ => "unknown",
    };

    internal static int? ComparePublished(string left, string right) =>
        Parse(left) is { Dev: false } first && Parse(right) is { Dev: false } second
            ? first.CompareTo(second) : null;

    internal static (string? Stable, string? Preview) Latest(IEnumerable<string> releases)
    {
        (string? Raw, OrderKey? Key) stable = (null, null), preview = (null, null);
        foreach (var raw in releases)
        {
            if (Parse(raw) is not { Dev: false } key) continue;
            if (key.Pre == 3)
            {
                if (key.CompareTo(stable.Key) > 0) stable = (raw, key);
            }
            else if (key.CompareTo(preview.Key) > 0)
            {
                preview = (raw, key);
            }
        }
        return (stable.Raw, preview.Raw);
    }
}
