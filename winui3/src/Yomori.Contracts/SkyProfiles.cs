using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yomori.Contracts;

// These records carry private instructions. Only the paired desktop editor may request them.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SkyWindowProfile(string Id, string Name, string Channel, string Program, string Strategy,
    int Horizontal, int Vertical, bool Invert, string Template)
{
    public override string ToString() => "Skydive window preferences";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SkyProfileEdit(string Id, SkyWindowProfile? Value)
{
    public const int MaxLength = 12000;
    public override string ToString() => "Skydive window edit";

    public static SkyProfileEdit Parse(string? json)
    {
        if (json is { Length: > 0 and <= MaxLength })
        {
            try
            {
                var edit = JsonSerializer.Deserialize<SkyProfileEdit>(json);
                // A missing Value must never turn a truncated input into a delete.
                if (edit != null && JsonSerializer.Serialize(edit) == json &&
                    Guid.TryParseExact(edit.Id, "N", out var id) && id != Guid.Empty &&
                    (edit.Value == null || edit.Value.Id == edit.Id)) return edit;
            }
            catch (JsonException) { }
        }
        throw new InvalidOperationException("窗口配置格式无效，请重新编辑。");
    }
}

public sealed record SkyProfilesPage(string Version, int Offset, int Total, string Selected, SkyWindowProfile[] Rows)
{
    public const int PageSize = 4;
    public const int Maximum = 1024;
    public override string ToString() => "Skydive window page";

    public static async Task<SkyProfilesPage> ReadAsync(string version, Func<int, Task<string?>> fetch)
    {
        var rows = new List<SkyWindowProfile>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SkyProfilesPage? first = null;
        do
        {
            var text = await fetch(rows.Count);
            var page = text is { Length: > 0 and <= 65536 } ? JsonSerializer.Deserialize<SkyProfilesPage>(text) : null;
            if (page == null || page.Version != version || page.Offset != rows.Count || page.Total is < 0 or > Maximum ||
                page.Selected == null || (first != null && (first.Total != page.Total || first.Selected != page.Selected)) ||
                page.Rows?.Length != Math.Min(PageSize, page.Total - rows.Count)) throw new InvalidDataException();
            first ??= page;
            foreach (var item in page.Rows)
            {
                if (item == null || !Guid.TryParseExact(item.Id, "N", out _) || !ids.Add(item.Id) ||
                    item.Name == null || item.Program == null || item.Channel == null || item.Template == null ||
                    item.Strategy == null) throw new InvalidDataException();
                rows.Add(item);
            }
        } while (rows.Count < first.Total);
        if (first.Selected.Length > 0 && !rows.Any(row => row.Id == first.Selected)) throw new InvalidDataException();
        return first with { Rows = rows.ToArray() };
    }
}
