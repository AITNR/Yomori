using System;
using System.ComponentModel;
using Yomori.Services;

namespace Yomori.Views;

public sealed class MasPluginCard : INotifyPropertyChanged
{
    internal MasPluginCard(MasListing listing, bool preview, Action<MasPluginCard> read, Action<MasPluginCard, bool> choose)
    {
        Listing = listing;
        Preview = preview;
        Read = read;
        Choose = choose;
    }

    internal MasListing Listing { get; set; }
    internal bool Preview { get; set; }
    internal MasCatalog.UpstreamDecision? MarketDecision { get; set; }
    internal MasCatalog.ReleaseChoices? Choices { get; set; }
    internal MasListing? EvaluatedCandidate { get; set; }
    internal MasListing? EvaluationInProgress { get; set; }
    internal MasCatalog.UpstreamDecision? CandidateDecision { get; set; }
    internal bool Loading { get; set; }
    internal bool LookupFailed { get; set; }
    internal Action<MasPluginCard> Read { get; }
    internal Action<MasPluginCard, bool> Choose { get; }

    internal string Key => MasCatalog.NormalizeDistribution(Listing.Package) + "|" + Listing.UpstreamPluginId;
    public string Name => Listing.Name;
    public string Metadata => string.Join(" · ", new[] { Listing.Package, Listing.Category });
    internal string SearchText => string.Join(" ", new[] { Name, Metadata, Listing.Author, Listing.Description });
    public string VersionAccessibleName => $"{Name}，{ChannelName}，{VersionLabel}，选择版本渠道";
    internal string ChannelName => Preview ? "测试版" : "正式版";
    internal MasListing? Candidate => CandidateFor(Preview);
    internal MasCatalog.UpstreamDecision? Decision => Candidate is { } current &&
        current.Version == EvaluatedCandidate?.Version ? CandidateDecision :
        Candidate?.Version == Listing.Version ? MarketDecision : null;
    private string MarketChannel => MarketDecision?.Channel is "stable" or "preview" or "dev"
        ? MarketDecision.Channel : MasReleaseVersion.Channel(Listing.Version);
    public string VersionLabel => Candidate is { } version ? "v" + version.Version :
        Loading ? "读取中…" :
        !Preview && Choices is null && MarketDecision is null ? (Listing.FromUpstream ? "市场 v" : "随包 v") + Listing.Version :
        Choices is not null ? "暂无" + ChannelName : "版本未获取";
    internal MasListing? CandidateFor(bool preview)
    {
        if (Choices is { } releases)
        {
            var candidate = preview ? releases.Preview : releases.Stable;
            // The data station still remains the authority for its market selection.
            if (!preview && MarketChannel == "stable" && Listing.FromUpstream)
                return Listing;
            if (candidate is not null) return candidate;
        }
        return MarketChannel == (preview ? "preview" : "stable") ? Listing : null;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Refresh()
    {
        foreach (var name in new[] { nameof(Name), nameof(Metadata), nameof(VersionLabel), nameof(VersionAccessibleName) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
