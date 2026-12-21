using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Yomori.Services;

internal sealed record MasCommunityCompatibility(
    bool Declared, bool Compatible, string Required, string Current, string Message)
{
    internal bool CanInstall => Declared && Compatible;
}

/// <summary>
/// Compares only the compatibility ranges declared by a community plugin
/// (auto-mas-core Requires-Dist and explicit MAS backend/API ranges) with the
/// trusted runtime currently embedded in this build.
/// </summary>
internal static class MasCommunityCompat
{
    private static readonly Regex ProjectName = new(
        @"^\s*([A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?)\s*(?:\[[^\]]*\])?\s*(.*)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex VersionPattern = new(
        @"^\s*v?(?:(?<epoch>\d+)!)?(?<release>\d+(?:\.\d+)*)(?:(?<pre>a|b|c|rc|alpha|beta|pre|preview)\.?(?<prenum>\d*))?(?:[.-]?(?:post|rev|r)\.?(?<post>\d*))?(?:[.-]?dev\.?(?<dev>\d*))?(?:\+(?<local>[a-z0-9]+(?:[._-][a-z0-9]+)*))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SpecifierPattern = new(
        @"^\s*(?<op>===|==|!=|~=|>=|<=|>|<)\s*(?<version>[^\s,]+)\s*$",
        RegexOptions.CultureInvariant);

    internal static MasCommunityCompatibility Evaluate(MasListing listing)
    {
        var requires = listing.UpstreamRequirements.Length > 0
            ? listing.UpstreamRequirements : listing.RequiresDist;
        return Evaluate(requires, listing.RequiresBackend, listing.RequiresApi);
    }

    internal static MasCommunityCompatibility Evaluate(
        IEnumerable<string>? requiresDist, string? requiresBackend, string? requiresApi)
    {
        var coreSpecs = new List<string>();
        if (requiresDist is not null)
        {
            foreach (var raw in requiresDist)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (TryParseRequirement(raw, out var name, out var spec) &&
                    NormalizeProject(name) == "auto-mas-core")
                {
                    if (!string.IsNullOrWhiteSpace(spec)) coreSpecs.Add(spec.Trim());
                }
            }
        }

        var backendSpec = (requiresBackend ?? string.Empty).Trim();
        var apiSpec = (requiresApi ?? string.Empty).Trim();
        var declared = coreSpecs.Count > 0 || backendSpec.Length > 0 || apiSpec.Length > 0;
        if (!declared) return Missing();

        var sdk = (MasComponents.SdkVersion ?? string.Empty).Trim();
        var backend = (MasComponents.BackendVersion ?? string.Empty).Trim();
        if (backend.Length == 0) backend = sdk;
        var currentParts = new List<string>();
        if (backend.Length > 0 && sdk.Length > 0 && string.Equals(sdk, backend, StringComparison.Ordinal))
            currentParts.Add("MAS 后端/SDK " + backend);
        else
        {
            if (backend.Length > 0) currentParts.Add("MAS 后端 " + backend);
            if (sdk.Length > 0) currentParts.Add("SDK " + sdk);
        }
        var current = currentParts.Count > 0 ? string.Join(" / ", currentParts) : "未记录";

        var requiredParts = new List<string>();
        var parsedAny = false;
        var compatible = true;
        foreach (var spec in coreSpecs)
        {
            if (!TryParseSpecifierSet(spec, out var clauses)) return Missing();
            parsedAny = true;
            requiredParts.Add("auto-mas-core " + CompactSpec(spec));
            if (sdk.Length == 0 || !clauses.Matches(sdk)) compatible = false;
        }
        if (backendSpec.Length > 0)
        {
            if (!TryParseSpecifierSet(backendSpec, out var clauses)) return Missing();
            parsedAny = true;
            requiredParts.Add("MAS 后端 " + CompactSpec(backendSpec));
            if (backend.Length == 0 || !clauses.Matches(backend)) compatible = false;
        }
        if (apiSpec.Length > 0)
        {
            if (!TryParseSpecifierSet(apiSpec, out var clauses)) return Missing();
            parsedAny = true;
            requiredParts.Add("MAS API/SDK " + CompactSpec(apiSpec));
            if (backend.Length == 0 || !clauses.Matches(backend)) compatible = false;
        }
        if (!parsedAny) return Missing();
        var required = string.Join("；", requiredParts);
        if (!compatible)
        {
            return new MasCommunityCompatibility(
                Declared: true,
                Compatible: false,
                Required: required,
                Current: current,
                Message: $"插件需要 MAS 后端/SDK {required}，当前为 {current}");
        }
        return new MasCommunityCompatibility(
            Declared: true,
            Compatible: true,
            Required: required,
            Current: current,
            Message: $"声明兼容 MAS 后端/SDK {required}，当前为 {current}");
    }

    internal static MasCommunityCompatibility Missing() => new(
        Declared: false,
        Compatible: false,
        Required: string.Empty,
        Current: string.Empty,
        Message: "缺少可判断的 MAS 后端/SDK 兼容声明");

    internal static bool TryParseRequirement(string requirement, out string name, out string spec)
    {
        name = string.Empty;
        spec = string.Empty;
        if (string.IsNullOrWhiteSpace(requirement)) return false;
        var main = requirement.Split(';', 2)[0].Trim();
        var match = ProjectName.Match(main);
        if (!match.Success) return false;
        name = match.Groups[1].Value;
        spec = match.Groups[2].Value.Trim();
        return name.Length > 0;
    }

    internal static bool TryParseSpecifierSet(string text, out SpecifierSet set)
    {
        set = new SpecifierSet(Array.Empty<Specifier>());
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0) return true;
        var clauses = new List<Specifier>();
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = SpecifierPattern.Match(part);
            if (!match.Success) return false;
            var op = match.Groups["op"].Value;
            var versionText = match.Groups["version"].Value.Trim();
            if (op == "===")
            {
                clauses.Add(new Specifier(op, null, versionText, versionText, false));
                continue;
            }
            var wildcard = versionText.EndsWith(".*", StringComparison.Ordinal);
            var parseText = wildcard ? versionText[..^2] : versionText;
            if (!Version.TryParse(parseText, out var version)) return false;
            if (wildcard && op is not ("==" or "!=")) return false;
            if (op == "~=")
            {
                if (version.Release.Length < 2) return false;
                clauses.Add(new Specifier(">=", version, string.Empty, versionText, false));
                clauses.Add(new Specifier("~~", version, string.Empty, versionText, false));
                continue;
            }
            clauses.Add(new Specifier(op, version, wildcard ? versionText : string.Empty, versionText, wildcard));
        }
        set = new SpecifierSet(clauses);
        return true;
    }

    private static string CompactSpec(string spec) =>
        string.Join(",", spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    internal static string NormalizeProject(string name)
    {
        var lower = (name ?? string.Empty).Trim().ToLowerInvariant();
        return Regex.Replace(lower, "[-_.]+", "-");
    }

    internal sealed record SpecifierSet(IReadOnlyList<Specifier> Clauses)
    {
        internal bool Matches(string versionText)
        {
            foreach (var clause in Clauses)
            {
                if (!clause.Matches(versionText)) return false;
            }
            return true;
        }
    }

    internal sealed record Specifier(
        string Op, Version? ParsedVersion, string WildcardText, string RawVersion, bool Wildcard)
    {
        internal bool Matches(string candidateText)
        {
            if (Op == "===") return string.Equals(candidateText.Trim(), RawVersion, StringComparison.Ordinal);
            if (!Version.TryParse(candidateText, out var candidate)) return false;
            var expected = ParsedVersion;
            if (expected is null) return false;
            if (Op == "~~")
            {
                // ~= X.Y.Z means >= X.Y.Z and prefix X.Y.*
                var prefix = expected.Release[..^1];
                return candidate.SameEpoch(expected) && candidate.ReleasePrefixMatches(prefix);
            }
            if (Wildcard)
            {
                var prefixOk = candidate.SameEpoch(expected) && candidate.ReleasePrefixMatches(expected.Release);
                return Op == "==" ? prefixOk : !prefixOk;
            }
            var comparison = candidate.CompareTo(expected);
            return Op switch
            {
                "==" => comparison == 0,
                "!=" => comparison != 0,
                ">=" => comparison >= 0,
                "<=" => comparison <= 0,
                ">" => comparison > 0,
                "<" => comparison < 0,
                _ => false,
            };
        }
    }

    internal sealed class Version : IComparable<Version>
    {
        private Version(long epoch, long[] release, int preKind, int preNumber, int post, int dev, string local)
        {
            Epoch = epoch;
            Release = release;
            PreKind = preKind;
            PreNumber = preNumber;
            Post = post;
            Dev = dev;
            Local = local;
        }

        internal long Epoch { get; }
        internal long[] Release { get; }
        internal int PreKind { get; }
        internal int PreNumber { get; }
        internal int Post { get; }
        internal int Dev { get; }
        internal string Local { get; }

        internal static bool TryParse(string text, out Version version)
        {
            version = null!;
            var match = VersionPattern.Match(text ?? string.Empty);
            if (!match.Success) return false;
            if (!long.TryParse(match.Groups["epoch"].Value.Length == 0 ? "0" : match.Groups["epoch"].Value,
                    out var epoch)) return false;
            var release = new List<long>();
            foreach (var part in match.Groups["release"].Value.Split('.'))
            {
                if (!long.TryParse(part, out var number)) return false;
                release.Add(number);
            }
            var preText = match.Groups["pre"].Value.ToLowerInvariant();
            var preKind = preText switch
            {
                "a" or "alpha" => 1,
                "b" or "beta" => 2,
                "c" or "rc" or "pre" or "preview" => 3,
                _ => 0,
            };
            var preNum = 0;
            if (preKind > 0 && match.Groups["prenum"].Value.Length > 0 &&
                !int.TryParse(match.Groups["prenum"].Value, out preNum)) return false;
            var post = -1;
            if (match.Groups["post"].Success)
            {
                post = 0;
                if (match.Groups["post"].Value.Length > 0 &&
                    !int.TryParse(match.Groups["post"].Value, out post)) return false;
            }
            var dev = -1;
            if (match.Groups["dev"].Success)
            {
                dev = 0;
                if (match.Groups["dev"].Value.Length > 0 &&
                    !int.TryParse(match.Groups["dev"].Value, out dev)) return false;
            }
            version = new Version(epoch, release.ToArray(), preKind, preNum, post, dev,
                match.Groups["local"].Value.ToLowerInvariant());
            return true;
        }

        internal bool SameEpoch(Version other) => Epoch == other.Epoch;

        internal bool ReleasePrefixMatches(long[] prefix)
        {
            if (Release.Length < prefix.Length) return false;
            for (var index = 0; index < prefix.Length; index++)
            {
                if (Release[index] != prefix[index]) return false;
            }
            return true;
        }

        private int Stage
        {
            get
            {
                if (PreKind > 0) return 1;
                if (Post >= 0) return 3;
                if (Dev >= 0) return 0;
                return 2;
            }
        }

        public int CompareTo(Version? other)
        {
            if (other is null) return 1;
            var epoch = Epoch.CompareTo(other.Epoch);
            if (epoch != 0) return epoch;
            var length = Math.Max(Release.Length, other.Release.Length);
            for (var index = 0; index < length; index++)
            {
                var left = index < Release.Length ? Release[index] : 0;
                var right = index < other.Release.Length ? other.Release[index] : 0;
                var compared = left.CompareTo(right);
                if (compared != 0) return compared;
            }
            var stage = Stage.CompareTo(other.Stage);
            if (stage != 0) return stage;
            if (PreKind > 0 || other.PreKind > 0)
            {
                var kind = PreKind.CompareTo(other.PreKind);
                if (kind != 0) return kind;
                var number = PreNumber.CompareTo(other.PreNumber);
                if (number != 0) return number;
            }
            var post = Post.CompareTo(other.Post);
            if (post != 0) return post;
            if (Dev < 0 && other.Dev >= 0) return 1;
            if (Dev >= 0 && other.Dev < 0) return -1;
            if (Dev >= 0 && other.Dev >= 0)
            {
                var dev = Dev.CompareTo(other.Dev);
                if (dev != 0) return dev;
            }
            return string.CompareOrdinal(Local, other.Local);
        }
    }
}
