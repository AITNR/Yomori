using System;
using System.Linq;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Syntax;

namespace Yomori.Services;

internal static class ReleaseNotesMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .DisableHtml()
        .Build();

    internal static MarkdownDocument Parse(string notes) => Markdown.Parse(notes, Pipeline);

    // 管道表格的列定义可能包含末尾管道旁的空列，以实际单元格为准。
    internal static int GetTableColumnCount(Table table) =>
        table.OfType<TableRow>().Select(row => row.Count).DefaultIfEmpty().Max();

    internal static Uri? GetWebLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri : null;
}
