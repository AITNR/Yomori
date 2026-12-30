using Microsoft.UI.Xaml.Media;
using System.Linq;
using Yomori.Models;

namespace Yomori.Views;

public sealed record ScriptCatalogBadge(string Label, string Description, Brush Color);

public sealed record ScriptCatalogItem(LaunchProject Project, string Metadata, ScriptCatalogBadge[] Badges)
{
    public string Name => Project.Name;
    public string Compatibility { get; } = string.Join(" · ", Badges.Select(badge => badge.Description));
    public string AccessibleName => $"{Name}，{Metadata}，{Compatibility}";
    public string SearchText => $"{Name} {Project.Id} {Metadata} {Compatibility} {string.Join(" ", Project.Entries)}";
}
